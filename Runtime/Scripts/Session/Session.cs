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

        /// <summary>当前代次的连接绑定；断线后置空，恢复成功后替换为新绑定。</summary>
        private SessionBinding _connection;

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

        /// <summary>当前代次是否已绑定并允许收发业务帧。</summary>
        public bool IsConnected
        {
            get
            {
                lock (_connectionGate) return _connection?.Started == true;
            }
        }

        /// <summary>当前套接字已释放，但逻辑会话仍在恢复窗口内。</summary>
        public bool IsSuspended
        {
            get
            {
                lock (_connectionGate) return _expiry != null;
            }
        }

        /// <summary>直接绑定一条普通连接；需要恢复握手时由端点负责绑定。</summary>
        public void Attach(TcpClient client)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            Attach(new TcpConnection(client, MaxFrameBytes));
        }

        /// <summary>接管一条消息连接，启动 RPC 收发与心跳。</summary>
        public void Attach(ConnectionBase connection) => Bind(connection, 0, false);

        /// <summary>
        /// 把一条物理连接绑定到本会话并启动收发。
        /// 校验：会话未释放、没有既有连接、恢复状态与本次意图一致、恢复未过期、
        /// 需要主线程的会话必须有主线程调度入口、心跳配置合法。
        /// </summary>
        /// <param name="client">已连接的物理连接。</param>
        /// <param name="retentionMs">恢复窗口长度；0 表示断线即结束。</param>
        /// <param name="resume">本次绑定是否用于恢复既有会话。</param>
        /// <param name="start">是否立即启动读循环与心跳；服务端握手确认前传 false。</param>
        internal void Bind(ConnectionBase client, int retentionMs, bool resume, bool start = true)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            lock (_connectionGate)
            {
                if (_disposed) throw new ObjectDisposedException(GetType().Name);
                if (_connection != null || resume != (_expiry != null))
                    throw new InvalidOperationException("会话状态不允许绑定该连接。");
                if (resume && System.Diagnostics.Stopwatch.GetTimestamp() >= _expiresAt)
                {
                    Terminate("RESUME_EXPIRED");
                    throw new InvalidOperationException("会话恢复窗口已结束。");
                }

                if (_registry.RequiresMainThread && DispatchOnMainThread == null)
                    throw new InvalidOperationException("主线程 RPC 需要通过 RpcNetworkManager 创建端点。");

                int idle = HeartbeatIdleMilliseconds;
                int timeout = HeartbeatTimeoutMilliseconds;
                if (idle <= 0 || timeout <= 0) throw new InvalidOperationException("心跳配置必须为正数。");
                if (client.IsClosed) throw new IOException("连接已关闭。");
                var connection = new SessionBinding(this, client, idle, timeout);
                _expiry?.Dispose();
                _expiry = null;
                _retentionMs = retentionMs;
                _connection = connection;
                if (start) connection.Start();
            }
        }

        /// <summary>服务端写完握手确认帧后才允许发送 RPC，避免业务帧抢占握手响应。</summary>
        internal void Activate(ConnectionBase socket)
        {
            lock (_connectionGate)
            {
                if (_connection == null || !_connection.Owns(socket)) throw new IOException("握手连接已释放。");
                _connection.Start();
            }
        }

        /// <summary>主动丢弃当前传输，保留逻辑会话供恢复；永久退出请调用 Dispose。</summary>
        public void Suspend()
        {
            SessionBinding connection;
            lock (_connectionGate)
            {
                if (_disposed) throw new ObjectDisposedException(GetType().Name);
                if (_retentionMs == 0) throw new InvalidOperationException("当前会话未启用恢复。");
                connection = _connection;
            }

            connection?.Close("CONNECTION_LOST");
        }

        /// <summary>回收旧连接。只有当前代次可以挂起会话；已排队的旧定时器不能终止新连接。</summary>
        /// <param name="connection">刚断开的绑定，若不是当前代次则忽略。</param>
        /// <param name="reason">断开原因，作为会话结束时的原因文本。</param>
        private void Lost(SessionBinding connection, string reason)
        {
            lock (_connectionGate)
            {
                if (_connection != connection) return;
                _connection = null;
                if (_retentionMs == 0)
                {
                    _disposed = true;
                    _closed.TrySetResult(reason);
                }
                else
                {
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
        }

        /// <summary>永久释放会话与恢复定时器。主动释放后不能再接入新套接字。</summary>
        public void Dispose() => Terminate("CONNECTION_CLOSED");

        internal void Terminate(string reason)
        {
            SessionBinding connection;
            lock (_connectionGate)
            {
                if (_disposed) return;
                _disposed = true;
                ReconnectKey = null;
                _expiry?.Dispose();
                _expiry = null;
                connection = _connection;
                _connection = null;
            }

            // 先关闭物理连接（取消在途读写），再清理业务状态并唤醒 Closed 等待者。
            connection?.Close(reason);
            // 外部可能仍持有旧代理；永久结束后解除可恢复会话对业务状态的引用。
            if (_retentionMs > 0) Blackboard.Clear();
            _closed.TrySetResult(reason);
            StateChanged?.Invoke();
            StateChanged = null;
        }
    }
}