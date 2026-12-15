using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>可接管消息连接的双向 RPC Session。网络路由只使用 MethodId，业务 Payload 使用 MemoryPack。</summary>
    public abstract partial class Session : IDisposable
    {
        /// <summary>
        /// 会话连接状态变化的内部通知。
        /// 端点（RpcPeer 等宿主）用它在主线程更新事件、清理握手记录；
        /// 注册于端点构造期间，永久结束时会被清空。
        /// </summary>
        internal event Action StateChanged;

        /// <summary>
        /// 主线程调度入口，由宿主（Unity 端点）在创建端点时注入。
        /// 标记为 RunOnMainThread 的入站方法通过它把 Controller 调用切回主线程；
        /// 纯服务器场景不需要 UI 时留空，此时绑定会拒绝主线程方法。
        /// </summary>
        internal Func<Func<Task<byte[]>>, CancellationToken, Task<byte[]>> DispatchOnMainThread { get; set; }

        /// <summary>默认允许的单帧最大负载长度：1 MiB。</summary>
        public const int DefaultMaxFrameBytes = 1024 * 1024;

        /// <summary>本会话接收帧的长度上限，构造时固定并交给分帧层使用。</summary>
        internal int MaxFrameBytes { get; }

        /// <summary>本会话的方法路由与 Controller 工厂，构造时 Seal，之后只读。</summary>
        private readonly RpcControllerRegistry _registry;

        /// <summary>保护会话绑定、恢复定时器和释放状态的锁；所有终态切换都在锁内完成。</summary>
        private readonly object _connectionGate = new object();

        /// <summary>当前会话用于收发 RPC 的连接；断线后清空，恢复成功后指向新的物理连接。</summary>
        private ConnectionBase _connection;

        /// <summary>可恢复会话的回收定时器；非 null 表示当前处于挂起窗口。</summary>
        private Timer _expiry;

        /// <summary>恢复窗口的截止时间（单调时钟时间戳），绑定新连接时校验是否过期。</summary>
        private long _expiresAt;

        /// <summary>恢复窗口长度（毫秒）；0 表示该会话不支持恢复。</summary>
        private int _retentionMs;

        /// <summary>会话是否已永久结束；结束后不能再绑定连接或发送请求。</summary>
        private bool _disposed;

        private readonly TaskCompletionSource<string> _closed =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>逻辑会话永久结束时返回原因。可恢复会话的临时断线由端点的 Suspended 事件通知。</summary>
        public Task<string> Closed => _closed.Task;

        /// <summary>本端 Session 子类声明的远端契约代理，类型 → 代理实例，构造时登记一次。</summary>
        private readonly System.Collections.Generic.Dictionary<Type, object> _remoteApis =
            new System.Collections.Generic.Dictionary<Type, object>();

        /// <summary>客户端持有的重连凭据，供 Connect(ip, port, key) 接回服务端原会话。请勿记录到日志。</summary>
        public string ReconnectKey { get; internal set; }

        /// <summary>
        /// 收到入站 RPC 时触发（已解析出方法描述符之后、真正调用 Controller 之前）。
        ///
        /// <para>
        /// 宿主可按会话订阅它，用来打「来自某一端的操作」日志
        /// （例如 FieldOps 对中控 / 客户端发起的操作）。订阅者抛出的异常不会影响请求处理。
        /// </para>
        /// </summary>
        public event Action<RpcMethodDescriptor> InboundRequested;

        /// <summary>取得当前连接为指定远端契约创建的代理。</summary>
        public TApi Remote<TApi>() where TApi : class
        {
            if (_remoteApis.TryGetValue(typeof(TApi), out object proxy)) return (TApi)proxy;
            throw new InvalidOperationException(GetType().Name + " 未声明远端契约 " + typeof(TApi).FullName);
        }

        /// <summary>由生成的 Session 构造函数在连接启动前注册一次。</summary>
        protected void RegisterRemote<TApi>(TApi proxy) where TApi : class
        {
            _remoteApis.Add(typeof(TApi), proxy ?? throw new ArgumentNullException(nameof(proxy)));
        }

        /// <summary>获取本端 Controller；RPC Controller 在交付前绑定当前连接。</summary>
        public T Local<T>() where T : VoyageForge.Rpc.Executor.ControllerBase
        {
            T controller = _registry.Controllers.Local<T>();
            if (controller is RpcControllerBase rpc) rpc.SetSession(this);
            return controller;
        }

        // 普通 Session 使用空介绍；泛型 Session 按注册类型读取业务正文。
        internal virtual void ReceiveHello(ReadOnlySpan<byte> payload, bool resume)
        {
            if (!payload.IsEmpty) throw new InvalidDataException("此会话未声明 Hello 类型。");
        }

        /// <summary>固定本会话的分发表和帧大小上限。调用 Attach 后开始收包和心跳。</summary>
        protected Session(RpcControllerRegistry registry, int maxFrameBytes = DefaultMaxFrameBytes)
        {
            _registry = registry ?? new RpcControllerRegistry();
            _registry.Seal();
            if (maxFrameBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));
            MaxFrameBytes = maxFrameBytes;
        }

        /// <summary>当前 Session 独有的应用上下文存储。RPC 框架不解释其中的键和值，也不内置鉴权。</summary>
        public ConcurrentDictionary<string, object> Blackboard { get; } =
            new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        /// <summary>当前已经完成接入的物理连接；初始、挂起和关闭期间返回 null。</summary>
        public ConnectionBase Connection
        {
            get
            {
                lock (_connectionGate) return !_closing && _connection?.IsClosed == false ? _connection : null;
            }
        }

        /// <summary>当前是否有可收发业务帧的连接。</summary>
        public bool IsConnected => Connection != null;

        /// <summary>当前套接字已释放，但逻辑会话仍在恢复窗口内。</summary>
        public bool IsSuspended
        {
            get
            {
                lock (_connectionGate) return _expiry != null;
            }
        }

        /// <summary>连续多久没有收到完整帧时发出 Ping。默认 15 秒，派生会话可在 Attach 前覆写。</summary>
        protected virtual int HeartbeatIdleMilliseconds => 15000;

        /// <summary>从开始发送 Ping 起，最多等待对端活动的时间。默认 10 秒，包含等待写锁的时间。</summary>
        protected virtual int HeartbeatTimeoutMilliseconds => 10000;

        // 只给本端发出的请求编号。恢复时替换的是 ConnectionBase，这个计数器随 Session 保留。
        private long _nextCallId;

        /// <summary>由生成的调用代理调用；TResponse 在编译期确定，避免运行时 Type 反射。</summary>
        public Task<TResult> InvokeAsync<TArgs, TResult>(ulong methodId, TArgs args, CancellationToken ct = default)
        {
            long id = Interlocked.Increment(ref _nextCallId);
            var request = new Request<TArgs>(methodId, id, args);
            return SendAsync<TResult>(request.MethodId, request.CallId, RpcWire.Encode(request.Data), ct);
        }

        /// <summary>发送已序列化的请求正文，以强类型结果完成对应的等待项。</summary>
        public Task<TResult> InvokeAsync<TResult>(ulong methodId, byte[] payload, CancellationToken ct = default)
            => SendAsync<TResult>(methodId, Interlocked.Increment(ref _nextCallId), payload, ct);

        private Task<TResult> SendAsync<TResult>(ulong methodId, long callId, byte[] body, CancellationToken ct)
        {
            var connection = Connection;
            if (connection == null) return Task.FromException<TResult>(new IOException("Session 当前没有可用连接。"));
            return connection.Outbound.SendAsync<TResult>(methodId, callId, body, ct);
        }

        /// <summary>在当前会话中按 MethodId 分发请求，返回成功标记和已编码的响应正文。</summary>
        internal async Task<(bool Success, byte[] Body)> ExecuteRequestAsync(Request<ReadOnlyMemory<byte>> request,
            CancellationToken ct)
        {
            if (!_registry.TryGet(request.MethodId, out RpcMethodDescriptor descriptor))
                return (false, RpcWire.Encode("METHOD_NOT_FOUND:0x" + request.MethodId.ToString("X16")));

            NotifyInboundRequested(descriptor);

            if (descriptor.RunOnMainThread)
            {
                // 标记为主线程的方法：后台只负责解码参数，真正的 Controller 调用
                // 交给宿主（RpcUnityDispatcher）在主线程执行，避免直接碰 Unity API。
                var invoke = descriptor.PrepareMainThreadCall(this, request, ct);
                return (true, await DispatchOnMainThread(invoke, ct).ConfigureAwait(false));
            }
            else
            {
                // 普通方法直接在当前接收线程执行，不阻塞读循环（await 期间下一包可继续派发）。
                return (true, await descriptor.Handler(this, request, ct).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// 通知入站请求订阅者；订阅者异常不能影响请求处理。
        /// </summary>
        /// <param name="descriptor">命中的本地方法描述符。</param>
        private void NotifyInboundRequested(RpcMethodDescriptor descriptor)
        {
            Action<RpcMethodDescriptor> listeners = InboundRequested;

            if (listeners == null) return;

            try
            {
                listeners(descriptor);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>直接绑定一条普通连接；需要恢复握手时由端点负责绑定。</summary>
        public void Attach(TcpClient client)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            Attach(new TcpConnection(client, MaxFrameBytes));
        }

        /// <summary>接管一条消息连接，启动 RPC 收发与心跳。</summary>
        public void Attach(ConnectionBase connection)
        {
            Attach(connection, 0, false);
            NotifyConnected();
        }

        /// <summary>端点在发送确认前检查会话是否可接入，期间保留原恢复期限。</summary>
        internal void ValidateAttach(bool resume)
        {
            lock (_connectionGate) CheckAttachState(resume);
        }

        // 调用方持有会话锁。确认前与实际接入时都要检查，以覆盖写确认期间到期的情况。
        private (int Idle, int Timeout) CheckAttachState(bool resume)
        {
            if (_disposed || _closing) throw new ObjectDisposedException(GetType().Name);
            if (_connection != null || resume != (_expiry != null))
                throw new InvalidOperationException("会话状态不允许接入该连接。");
            if (resume && System.Diagnostics.Stopwatch.GetTimestamp() >= _expiresAt)
            {
                Terminate("RESUME_EXPIRED");
                throw new InvalidOperationException("会话恢复窗口已结束。");
            }
            if (_registry.RequiresMainThread && DispatchOnMainThread == null)
                throw new InvalidOperationException("主线程 RPC 需要将端点接入 Unity 主线程派发器。");
            int idle = HeartbeatIdleMilliseconds;
            int timeout = HeartbeatTimeoutMilliseconds;
            if (idle <= 0 || timeout <= 0)
                throw new InvalidOperationException("心跳配置必须为正数。");
            return (idle, timeout);
        }

        /// <summary>确认后接入连接。激活失败时保留挂起的原会话及其到期定时器。</summary>
        internal void Attach(ConnectionBase connection, int retentionMs, bool resume)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            lock (_connectionGate)
            {
                // 写握手确认和回到宿主线程之间，会话可能过期或被业务主动关闭。
                var heartbeat = CheckAttachState(resume);
                _connection = connection;
                try
                {
                    // 自定义传输可能在启动时同步交付首包；此时业务也应能使用当前连接反向调用。
                    connection.StartRpc(this, heartbeat.Idle, heartbeat.Timeout);
                    if (connection.IsClosed) throw new IOException("接入期间连接已关闭。");
                }
                catch
                {
                    _connection = null;
                    throw;
                }

                hostDeliversClose = retentionMs > 0;
                _retentionMs = retentionMs;
                _expiry?.Dispose();
                _expiry = null;
            }
        }

        /// <summary>主动丢弃当前传输，保留逻辑会话供恢复；永久退出请调用 Dispose。</summary>
        public void Suspend()
        {
            ConnectionBase connection;
            lock (_connectionGate)
            {
                if (_disposed || _closing) throw new ObjectDisposedException(GetType().Name);
                if (_retentionMs == 0) throw new InvalidOperationException("当前会话未启用恢复。");
                connection = _connection;
            }

            connection?.Close("CONNECTION_LOST");
        }

        /// <summary>回收旧连接。只有当前代次可以挂起会话；已排队的旧定时器不能终止新连接。</summary>
        /// <param name="connection">刚断开的绑定，若不是当前代次则忽略。</param>
        /// <param name="reason">断开原因，作为会话结束时的原因文本。</param>
        internal void Lost(ConnectionBase connection, string reason)
        {
            lock (_connectionGate)
            {
                if (_connection != connection) return;
                if (_closing)
                {
                    Terminate(_peerClosing ? "PEER_CLOSED" : "CONNECTION_CLOSED");
                    return;
                }
                _connection = null;
                // 候选连接在激活期间同步关闭时，原恢复定时器仍然有效。
                if (_expiry != null) return;
                if (_retentionMs == 0)
                {
                    _disposed = true;
                    _closed.TrySetResult(reason);
                }
                else
                {
                    LastSuspensionReason = reason;
                    Timer timer = null;
                    timer = new Timer(_ =>
                    {
                        lock (_connectionGate)
                        {
                            if (_expiry == timer) Terminate("RESUME_EXPIRED");
                        }
                    }, null, Timeout.Infinite, Timeout.Infinite);
                    _expiresAt = System.Diagnostics.Stopwatch.GetTimestamp() +
                                 (long)(_retentionMs * (System.Diagnostics.Stopwatch.Frequency / 1000.0));
                    _expiry = timer;
                    timer.Change(_retentionMs, Timeout.Infinite);
                }
            }

            StateChanged?.Invoke();
            if (Closed.IsCompleted) DeliverUnhostedClose();
        }

        /// <summary>永久释放会话与恢复定时器。主动释放后不能再接入新套接字。</summary>
        public void Dispose()
        {
            // Unity 同步卸载时仅给已连接的传输一个很短的发包窗口，不依赖主线程派发。
            Task<bool> sent = null;
            lock (_connectionGate)
            {
                if (!_disposed && !_closing && _connection != null)
                {
                    _closing = true;
                    sent = SendControlAsync(_connection, CmdOp.SessionClose);
                }
            }
            sent?.Wait(100);
            Terminate("CONNECTION_CLOSED");
        }

        internal void Terminate(string reason)
        {
            ConnectionBase connection;
            lock (_connectionGate)
            {
                if (_disposed) return;
                _disposed = true;
                _acknowledged?.TrySetResult(false);
                ResumeClient = null;
                ReconnectKey = null;
                _expiry?.Dispose();
                _expiry = null;
                connection = _connection;
                _connection = null;
                // 一次发布完整的逻辑终态，避免另一个 Stop 看到已释放标记却仍在等待 Closed。
                if (_retentionMs > 0) Blackboard.Clear();
                _closed.TrySetResult(reason);
            }

            // 传输关闭会触发外部回调，放在会话锁外执行。
            connection?.Close(reason);
            StateChanged?.Invoke();
            StateChanged = null;
            DeliverUnhostedClose();
        }
    }
}
