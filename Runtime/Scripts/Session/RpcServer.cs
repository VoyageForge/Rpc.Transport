using System;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>按类型创建会话，管理恢复凭据及服务端持有的逻辑会话。</summary>
    public abstract class RpcServer : IDisposable
    {
        internal RpcEventQueue Events { get; } = new RpcEventQueue();
        private readonly int retentionMs;
        public const int DefaultHandshakeTimeoutMilliseconds = RpcEventQueue.DefaultHandshakeTimeoutMilliseconds;
        public int HandshakeTimeoutMilliseconds
        {
            get => Events.HandshakeTimeoutMilliseconds;
            set => Events.HandshakeTimeoutMilliseconds = value;
        }

        public event Action<Session> Connected;
        public event Action<Session, string> Disconnected;
        public event Action<Session> Suspended;
        public event Action<Session> Resumed;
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

        /// <summary>会话类型 → 创建工厂；首次接入时调用，恢复时不再调用。</summary>
        private readonly Dictionary<string, (Func<Session> Create, byte[] Hello)> factories = new(StringComparer.Ordinal);

        /// <summary>恢复凭据（Base64）→ 会话记录；客户端携带凭据时据此找回旧会话。</summary>
        private readonly Dictionary<string, SavedSession> tickets = new();

        /// <summary>会话 → 服务端记录；会话结束或恢复窗口失效时移除。</summary>
        private readonly Dictionary<Session, SavedSession> saved = new();

        // 握手确认写完前由服务端持有候选会话，退出时也能找到并释放它。
        private readonly HashSet<Session> unpublishedSessions = new();

        private readonly List<Session> sessions = new List<Session>();
        private readonly IReadOnlyList<Session> sessionView;

        /// <summary>已发布的会话，包含挂起会话。后台自动调度时返回快照，宿主线程使用只读视图。</summary>
        public IReadOnlyList<Session> Sessions
        {
            get
            {
                if (!Events.IsBackground) return sessionView;
                lock (Events.Gate) return sessions.ToArray();
            }
        }

        protected RpcServer(int retentionMilliseconds)
        {
            if (retentionMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(retentionMilliseconds));
            retentionMs = retentionMilliseconds;
            sessionView = sessions.AsReadOnly();
        }

        /// <summary>登记双方约定的会话类型，工厂仅在首次接入时调用。</summary>
        public void RegisterSession(string kind, Func<Session> create)
        {
            Events.EnsureActive();
            SessionOpenRequest.ValidateKind(kind);
            factories.Add(kind, (create ?? throw new ArgumentNullException(nameof(create)), null));
        }

        public void RegisterSession<T>(string kind) where T : Session, new() =>
            RegisterSession(kind, () => new T());

        /// <summary>指定该 Kind 在 SessionReady 中返回的本端介绍，包括恢复应答。</summary>
        public void RegisterSession<T, THello>(string kind, THello hello, Func<T> create = null)
            where T : Session, new() where THello : Hello
        {
            Events.EnsureActive();
            SessionOpenRequest.ValidateKind(kind);
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            var bytes = MemoryPack.MemoryPackSerializer.Serialize(hello);
            if (bytes.Length + SessionOpenRequest.KeyBytes > SessionOpenRequest.MaxBytes)
                throw new ArgumentException("握手应答过大。", nameof(hello));
            factories.Add(kind, (create ?? (() => new T()), bytes));
        }

        /// <summary>同一逻辑会话在首次连接及以后各次恢复之间共享的服务端记录。</summary>
        private sealed class SavedSession
        {
            /// <summary>客户端声明的会话类型，恢复时必须与原类型一致。</summary>
            public string Kind;

            /// <summary>服务端签发的 32 字节恢复凭据；首次握手时回传给客户端。</summary>
            public byte[] Ticket;

            /// <summary>这条记录对应的逻辑会话。</summary>
            public Session Session;

            // 正在绑定的物理连接；握手完成或失败后清空，避免并发接管。
            public ConnectionBase Attempt;

            /// <summary>是否已向业务通知过挂起，避免重复触发 Suspended。</summary>
            public bool Announced;
        }

        /// <summary>派生端点停止监听（关闭监听套接字）。</summary>
        protected abstract void StopListening();

        /// <summary>会话绑定前配置物理连接（例如切换业务帧长度上限）；默认不处理。</summary>
        /// <param name="connection">即将绑定的连接。</param>
        /// <param name="maxBytes">会话允许的最大帧长。</param>
        protected virtual void ConfigureConnection(ConnectionBase connection, int maxBytes)
        {
        }

        /// <summary>停止监听，并释放未交付的候选会话与全部恢复记录。</summary>
        private void StopCore()
        {
            StopListening();
            foreach (var session in unpublishedSessions) session.Dispose();
            unpublishedSessions.Clear();
            tickets.Clear();
            saved.Clear();
            var closing = sessions.ToArray();
            sessions.Clear();
            foreach (var session in closing) session.Dispose();
            foreach (var session in closing) session.NotifyClosed();
        }

        private void Forget(Session session)
        {
            if (!saved.TryGetValue(session, out var state)) return;
            saved.Remove(session);
            sessions.Remove(session);
            tickets.Remove(Convert.ToBase64String(state.Ticket));
            state.Attempt?.Dispose();
            session.NotifyClosed();
            Disconnected?.Invoke(session, session.Closed.Result);
        }

        private void Announce(SavedSession state)
        {
            if (state.Announced) return;
            state.Announced = true;
            state.Session.NotifySuspended();
            Suspended?.Invoke(state.Session);
        }

        /// <summary>服务端接收 SessionOpen，在创建会话和查找旧会话之间选择一条路径。</summary>
        protected void AcceptConnection(ConnectionBase socket)
        {
            Events.EnsureActive();
            if (socket == null) throw new ArgumentNullException(nameof(socket));
            if (Events.PendingCount >= 64)
            {
                socket.Dispose();
                return;
            }

            var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = SessionHandshake.ReceiveHandshakeAsync(socket, activated.Task, expectOpen: true);
            Events.WaitForSocket(socket, request, () => HandleSessionOpen(socket, request.Result, activated), null);
        }

        /// <summary>服务端按 SessionOpen 正文选择握手路径：按类型创建会话，携带凭据则查找旧会话并检查能否接回。</summary>
        private void HandleSessionOpen(ConnectionBase socket, RpcWire.Frame frame, TaskCompletionSource<bool> activated)
        {
            SessionOpenRequest request;
            try
            {
                request = SessionOpenRequest.Decode(frame.Payload);
            }
            catch (Exception)
            {
                Reject(socket, CmdOp.ResumeRejected);
                return;
            }

            if (request.ReconnectKey == null)
            {
                ConfirmServerSession(socket, new SavedSession { Kind = request.SessionKind, Ticket = NewTicket() },
                    activated, false, request.HelloPayload);
                return;
            }

            if (!tickets.TryGetValue(Convert.ToBase64String(request.ReconnectKey), out var state) ||
                state.Kind != request.SessionKind || state.Session.Closed.IsCompleted)
            {
                Reject(socket, CmdOp.ResumeRejected);
                return;
            }

            if (!state.Session.IsSuspended || state.Attempt != null)
            {
                Reject(socket, CmdOp.ResumeBusy);
                return;
            }

            state.Attempt = socket;
            try
            {
                Announce(state);
            }
            catch
            {
                state.Attempt = null;
                socket.Dispose();
                throw;
            }

            // Suspended 回调允许主动结束会话或释放端点。
            if (Events.Disposed || !state.Session.TryBeginResume())
            {
                state.Attempt = null;
                socket.Dispose();
                return;
            }

            ConfirmServerSession(socket, state, activated, true, request.HelloPayload);
        }

        /// <summary>预留接入位置，确认帧写完后再将连接装入已选定的会话并交付业务。</summary>
        private void ConfirmServerSession(ConnectionBase socket, SavedSession state,
            TaskCompletionSource<bool> activated, bool resume, byte[] helloPayload)
        {
            state.Attempt = socket;
            try
            {
                long run = Events.Generation;
                if (!resume)
                {
                    if (factories.TryGetValue(state.Kind, out var registration)) state.Session = registration.Create();
                }

                if (run != Events.Generation)
                {
                    state.Session?.Dispose();
                    socket.Dispose();
                    return;
                }

                if (state.Session == null)
                {
                    Reject(socket, CmdOp.ResumeRejected);
                    return;
                }

                state.Session.ReceiveHello(helloPayload, resume);
                if (run != Events.Generation || state.Session.Closed.IsCompleted)
                {
                    state.Session.Dispose();
                    socket.Dispose();
                    return;
                }
                ConfigureConnection(socket, state.Session.MaxFrameBytes);
                state.Session.Dispatcher.DispatchOnMainThread = Events.DispatchOnMainThread;
                state.Session.ValidateAttach(resume);
            }
            catch (Exception error)
            {
                AbortServerHandshake(state, resume);
                Reject(socket, CmdOp.ResumeRejected);
                ReportError(error);
                return;
            }

            if (!resume) unpublishedSessions.Add(state.Session);
            var hello = factories[state.Kind].Hello;
            var body = resume ? hello : state.Ticket;
            if (!resume && hello != null)
            {
                body = new byte[state.Ticket.Length + hello.Length];
                state.Ticket.CopyTo(body, 0);
                hello.CopyTo(body, state.Ticket.Length);
            }
            var reply = socket.SendAsync(CmdOp.SessionReady, body);
            Events.WaitForSocket(socket, reply, () =>
            {
                try
                {
                    state.Session.Attach(socket, retentionMs, resume);
                }
                catch (Exception error)
                {
                    socket.Dispose();
                    AbortServerHandshake(state, resume);
                    if (!(error is IOException || error is InvalidOperationException)) ReportError(error);
                    return;
                }

                activated.TrySetResult(true);
                unpublishedSessions.Remove(state.Session);
                state.Attempt = null;
                state.Announced = false;
                if (resume)
                {
                    state.Session.NotifyResumed();
                    Resumed?.Invoke(state.Session);
                }
                else
                {
                    sessions.Add(state.Session);
                    saved.Add(state.Session, state);
                    tickets.Add(Convert.ToBase64String(state.Ticket), state);
                    Events.Track(state.Session, () => Announce(state), () => Forget(state.Session));
                    state.Session.NotifyConnected();
                    if (!state.Session.Closed.IsCompleted) Connected?.Invoke(state.Session);
                }
            }, _ => AbortServerHandshake(state, resume));
        }

        /// <summary>新建但未交付的会话直接释放；恢复失败只释放占位，旧会话继续沿用原保留窗口。</summary>
        private void AbortServerHandshake(SavedSession state, bool resume)
        {
            state.Attempt = null;
            if (resume)
            {
                state.Session.CancelResume();
                return;
            }

            if (state.Session == null) return;
            unpublishedSessions.Remove(state.Session);
            state.Session.Dispose();
        }

        /// <summary>向客户端写回拒绝原因，写完即关闭这条握手连接；写失败或超时也会释放套接字。</summary>
        private void Reject(ConnectionBase socket, CmdOp reason) =>
            Events.WaitForSocket(socket, socket.SendAsync(reason, null), socket.Dispose, null);

        /// <summary>服务端为新会话生成 32 字节随机凭据，客户端重连时原样提交。</summary>
        private static byte[] NewTicket()
        {
            var bytes = new byte[SessionOpenRequest.KeyBytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }
    }
}
