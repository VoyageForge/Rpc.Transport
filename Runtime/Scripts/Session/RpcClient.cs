using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using System.Threading;

namespace VoyageForge.Rpc.Transport.Clients
{
    /// <summary>主动建立一条 RPC 会话，断线后使用原会话类型和凭据重试。</summary>
    public abstract partial class RpcClient<TSession> : IDisposable where TSession : Session
    {
        internal RpcEventQueue Events { get; } = new RpcEventQueue();
        private readonly int retentionMs;
        public const int DefaultHandshakeTimeoutMilliseconds = RpcEventQueue.DefaultHandshakeTimeoutMilliseconds;
        public int HandshakeTimeoutMilliseconds
        {
            get => Events.HandshakeTimeoutMilliseconds;
            set => Events.HandshakeTimeoutMilliseconds = value;
        }

        public event Action<TSession> Connected;
        public event Action<TSession, string> Disconnected;
        public event Action<TSession> Suspended;
        public event Action<TSession> Resumed;
        public event Action<Exception> Error;
        protected void ReportError(Exception error) => Error?.Invoke(error);

        public void Poll() => Events.Poll();
        public void Stop() => Events.Stop(this, StopCore, false);
        public void Dispose()
        {
            Events.Stop(this, StopCore, true);
            Suspended = Resumed = Connected = null;
            Disconnected = null;
            Error = null;
        }

        public void OnResult<TResult>(Task<TResult> call, Action<TResult> completed, Action<Exception> failed = null)
        {
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            Events.Watch(call, () => completed(call.GetAwaiter().GetResult()), failed ?? ReportError);
        }

        public void OnResult(Task call, Action completed, Action<Exception> failed = null) =>
            Events.Watch(call, completed, failed ?? ReportError);

        /// <summary>首次握手时告诉服务端的会话类型，决定服务端用哪个工厂创建会话。</summary>
        private readonly string kind;

        /// <summary>业务提供的本地会话工厂；仅在首次连接时调用，恢复不重复创建。</summary>
        private readonly Func<TSession> createSession;

        // Session-first 入口由调用方拥有实例，首次介绍校验失败后仍可重新拨号。
        internal bool CallerOwnsCandidate { get; set; }

        /// <summary>挂起期间仍是原实例，恢复时只替换底层连接。</summary>
        public TSession CurrentSession { get; private set; }

        protected RpcClient(string sessionKind, Func<TSession> create, int retentionMilliseconds = 30000)
        {
            if (retentionMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(retentionMilliseconds));
            retentionMs = retentionMilliseconds;
            SessionOpenRequest.ValidateKind(sessionKind);
            kind = sessionKind;
            createSession = create ?? throw new ArgumentNullException(nameof(create));
            RpcEventQueue.AttachHost?.Invoke(this, Events);
#if UNITY_5_3_OR_NEWER && !UNITY_EDITOR
            // Player 缺少派发器时，不能静默退回手动 Poll 或后台调度。
            Events.EnsureUnityDispatcher();
#endif
        }

        /// <summary>由具体传输创建物理连接、执行拨号并切换业务帧上限。</summary>
        protected abstract ConnectionBase CreateConnection(IPEndPoint address);
        protected abstract Task ConnectAsync(ConnectionBase connection, IPEndPoint address);
        protected abstract void ConfigureConnection(ConnectionBase connection, int maxFrameBytes);

        /// <summary>连接指定 IP 和端口。可恢复端点首次连接时 key 留空，恢复时传入服务端此前返回的 ReconnectKey。</summary>
        public void Start(string ip, int port, string key = null, Action<TSession> completed = null, Action<Exception> failed = null)
        {
            Events.EnsureActive();
            StartCore(new IPEndPoint(IPAddress.Parse(ip), port), key, null, completed, failed);
        }

        /// <summary>握手时发送本端的具体介绍。自动重连沿用首次发送的数据。</summary>
        public void Start<THello>(IPEndPoint address, THello hello, Action<TSession> completed = null,
            Action<Exception> failed = null, string key = null) where THello : Hello
        {
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            StartCore(address, key, MemoryPack.MemoryPackSerializer.Serialize(hello), completed, failed);
        }

        private void StartCore(IPEndPoint address, string key, byte[] hello, Action<TSession> completed, Action<Exception> failed)
        {
            Events.EnsureActive();
            if (address == null) throw new ArgumentNullException(nameof(address));
            if (string.IsNullOrEmpty(key))
            {
                OpenSession(address, null, null, completed, failed, hello);
                return;
            }
            byte[] ticket = Convert.FromBase64String(key);
            key = Convert.ToBase64String(ticket);
            if (ticket.Length != SessionOpenRequest.KeyBytes) throw new ArgumentException("重连凭据长度无效。", nameof(key));

            // 本端还持有旧会话时沿用其代理和黑板；新的客户端只恢复服务端状态。
            var state = CurrentSession;
            if (state != null)
            {
                if (!remoteAddress.Equals(address) || state.ReconnectKey != key || !state.IsSuspended || attempt != null)
                    throw new InvalidOperationException("客户端已有会话或正在握手。");
                OpenSession(address, ticket, state, completed, failed, hello ?? initialHello);
                return;
            }
            OpenSession(address, ticket, null, completed, failed, hello);
        }

        /// <summary>异步发起会话握手。宿主线程完成 Session 装配后调用 completed；失败交给 failed 或 Error。</summary>
        public void Start(IPEndPoint address, Action<TSession> completed = null, Action<Exception> failed = null)
        {
            Events.EnsureActive();
            if (address == null) throw new ArgumentNullException(nameof(address));
            OpenSession(address, null, null, completed, failed);
        }

        /// <summary>传输建连后发送 SessionOpen。首次握手携带类型，恢复握手同时携带原凭据。</summary>
        private void OpenSession(IPEndPoint address, byte[] ticket, TSession previous,
            Action<TSession> completed, Action<Exception> failed, byte[] hello = null)
        {
            if (Events.PendingCount != 0 || (previous == null && CurrentSession != null)) throw new InvalidOperationException("客户端已有会话或正在握手。");
            var socket = CreateConnection(address);
            if (previous != null)
            {
                CancelDelay();
                attempt = socket;
            }

            /// <summary>握手失败：首次连接直接报错；恢复连接安排重试，不终止本地会话。</summary>
            void OnFailure(Exception error)
            {
                if (previous == null) (failed ?? ReportError)(error);
                else
                {
                    RetryAfterFailure(previous);
                    if (!previous.Closed.IsCompleted) previous.NotifyReconnectFailed(error);
                    failed?.Invoke(error);
                }
            }

            var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>处理服务端会话应答：恢复被拒则终止旧会话，成功则绑定并激活。</summary>
            void OnReply(RpcWire.Frame response)
            {
                if (response.Op == CmdOp.ResumeRejected && previous != null)
                {
                    socket.Dispose();
                    var error = new IOException("服务端已拒绝恢复会话。");
                    previous.CancelResume();
                    if (!previous.Closed.IsCompleted) previous.NotifyReconnectFailed(error);
                    attempt = null;
                    previous.Terminate("RESUME_REJECTED");
                    failed?.Invoke(error);
                    return;
                }
                int expectedSize = ticket == null ? SessionOpenRequest.KeyBytes : 0;
                if (response.Op != CmdOp.SessionReady || response.Payload.Length < expectedSize)
                {
                    socket.Dispose();
                    OnFailure(new IOException("服务端未接受会话：" + response.Op));
                    return;
                }
                var key = ticket ?? response.Payload.AsSpan(0, expectedSize).ToArray();
                BindClientSession(socket, previous, address, key, hello, response.Payload.AsMemory(expectedSize),
                    activated, completed, OnFailure);
            }
            var reply = Exchange(socket, address, ticket, hello, activated.Task);
            Events.WaitForSocket(socket, reply, () => OnReply(reply.Result), OnFailure);
            if (previous != null)
            {
                AnnounceSuspension(previous);
                if (CurrentSession == previous && previous.TryBeginResume())
                    previous.NotifyReconnecting();
            }
        }

        /// <summary>客户端建立物理连接，发送 SessionOpen，然后等待服务端的会话应答。</summary>
        /// <param name="socket">本次握手使用的新套接字；等待期间由端点持有。</param>
        /// <param name="address">服务端监听地址。</param>
        /// <param name="ticket">首次连接传 null；恢复时传入原凭据。两种握手都序列化 SessionOpenRequest。</param>
        /// <param name="hello">按本端具体 DTO 类型编码的握手介绍。</param>
        /// <param name="activation">会话激活后完成，允许读循环继续处理下一包。</param>
        /// <returns>收到的握手应答帧，交给宿主事件队列 处理。</returns>
        /// <remarks>连接、写入和读取异常会传给 Events.WaitForSocket，由宿主线程关闭失败的套接字并派发失败回调。</remarks>
        private async Task<RpcWire.Frame> Exchange(ConnectionBase socket, IPEndPoint address, byte[] ticket, byte[] hello,
            Task activation)
        {
            await ConnectAsync(socket, address).ConfigureAwait(false);
            await socket.SendAsync(CmdOp.SessionOpen, new SessionOpenRequest { SessionKind = kind, ReconnectKey = ticket, HelloPayload = hello }.Encode()).ConfigureAwait(false);
            return await SessionHandshake.ReceiveHandshakeAsync(socket, activation, expectOpen: false).ConfigureAwait(false);
        }

        /// <summary>仅在宿主线程创建、注册会话和派发事件。恢复路径不会再次调用业务工厂。</summary>
        private void BindClientSession(ConnectionBase socket, TSession previous, IPEndPoint address,
            byte[] key, byte[] sentHello, ReadOnlyMemory<byte> hello, TaskCompletionSource<bool> activated,
            Action<TSession> completed, Action<Exception> failed)
        {
            bool resume = previous != null;
            var session = previous;
            try
            {
                long run = Events.Generation;
                session ??= createSession() ?? throw new InvalidOperationException("会话工厂返回空值。");
                session.ReceiveHello(hello.Span, resume);
                if (run != Events.Generation)
                {
                    session.Dispose();
                    socket.Dispose();
                    return;
                }
                ConfigureConnection(socket, session.MaxFrameBytes);
                session.Dispatcher.DispatchOnMainThread = Events.DispatchOnMainThread;
                session.Attach(socket, retentionMs, resume,
                    dialOwner: CallerOwnsCandidate && !resume ? this : null,
                    key: Convert.ToBase64String(key), resumeClient: () => ResumeAsync(session));
            }
            catch (Exception error)
            {
                socket.Dispose();
                if (!resume && !CallerOwnsCandidate) session?.Dispose();
                failed(error);
                return;
            }
            activated.TrySetResult(true);
            attempt = null;
            announced = false;
            retryDelayMs = InitialDelayMs;
            if (resume)
            {
                session.NotifyResumed();
                Resumed?.Invoke(session);
            }
            else
            {
                CurrentSession = session;
                remoteAddress = address;
                ticket = key;
                initialHello = sentHello;
                Events.Track(session, () => OnSuspended(session), () => Forget(session));
                session.NotifyConnected();
                if (!session.Closed.IsCompleted) Connected?.Invoke(session);
            }
            if (CurrentSession == session && !session.Closed.IsCompleted) completed?.Invoke(session);
        }
    }
}
