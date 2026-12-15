using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>统一在宿主线程派发事件，跟踪并释放握手中的连接。</summary>
    public abstract class RpcPeer<TSession> : IDisposable where TSession : Session
    {
        /// <summary>每个握手等待阶段默认允许 15 秒。</summary>
        public const int DefaultHandshakeTimeoutMilliseconds = 15000;

        private int handshakeTimeoutMilliseconds = DefaultHandshakeTimeoutMilliseconds;

        /// <summary>每次开始等待握手时读取，单位毫秒。已开始的等待沿用原期限。</summary>
        public int HandshakeTimeoutMilliseconds
        {
            get => handshakeTimeoutMilliseconds;
            set
            {
                if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value), "握手超时必须大于零。");
                handshakeTimeoutMilliseconds = value;
            }
        }

        /// <summary>由 Unity 端点注入的主线程调度入口；纯服务器端点留空，事件改由 Poll 交付。</summary>
        internal Func<Func<Task<byte[]>>, CancellationToken, Task<byte[]>> DispatchOnMainThread { get; set; }

        /// <summary>握手期间尚未交付的套接字；端点停止或握手超时时统一释放。</summary>
        private protected readonly HashSet<IDisposable> pendingSockets = new HashSet<IDisposable>();

        /// <summary>端点已交付的全部逻辑会话；场景切换或停止时逐个释放。</summary>
        private protected readonly List<TSession> sessions = new List<TSession>();

        // 独立端点由调用方交付事件；Unity 宿主直接提供共享主线程队列。
        private readonly Queue<Action> ready = new Queue<Action>();

        /// <summary>宿主提供的事件投递入口；为 null 时事件进入 <see cref="ready"/> 等待 Poll 消费。</summary>
        internal Action<Action> PostToHost { get; set; }

        /// <summary>本次运行期间的生命周期令牌；Stop 会取消它，使旧运行的事件与任务失效。</summary>
        private CancellationTokenSource runLifetime = new CancellationTokenSource();

        /// <summary>当前运行期间的取消令牌，供派生端点切分“本次启动”的有效范围。</summary>
        protected CancellationToken RunToken => runLifetime.Token;

        /// <summary>端点是否已永久释放；释放后拒绝启动新操作。</summary>
        private protected bool disposed;

        /// <summary>防止 Poll 重入的标记。</summary>
        private bool polling;

        /// <summary>
        /// 启动代次计数。每次 Stop 自增，异步握手完成后比对它，
        /// 以判断期间端点是否已重启或释放，避免把旧连接绑定到新运行上。
        /// </summary>
        protected long Generation { get; private set; }

        // 仅创建此端点的宿主订阅，主动释放时移出宿主的端点集合。
        internal event Action<IDisposable> Released;

        /// <summary>入站或出站连接绑定到 Session 后触发，出站连接随后执行自己的完成回调。</summary>
        public event Action<TSession> Connected;

        /// <summary>收到 Session 关闭通知时触发一次，同时给出关闭原因。释放整个端点会丢弃待派发事件。</summary>
        public event Action<TSession, string> Disconnected;

        /// <summary>接收连接失败或操作未指定失败回调时，向订阅方报告异常。</summary>
        public event Action<Exception> Error;

        /// <summary>可恢复会话断线进入保留窗口时触发，业务可据此提示“连接中断”。</summary>
        public event Action<TSession> Suspended;

        /// <summary>可恢复会话通过握手接回原会话时触发，业务可据此恢复界面状态。</summary>
        public event Action<TSession> Resumed;

        /// <summary>通知订阅方“会话已建立”，由派生端点在握手确认后调用。</summary>
        protected void NotifyConnected(TSession session)
        {
            session.NotifyConnected();
            if (!session.Closed.IsCompleted) Connected?.Invoke(session);
        }

        /// <summary>通知订阅方“会话转入挂起”，由派生端点在断线后调用。</summary>
        protected void NotifySuspended(TSession session)
        {
            session.NotifySuspended();
            Suspended?.Invoke(session);
        }

        /// <summary>通知订阅方“会话已恢复”，由派生端点在恢复握手确认后调用。</summary>
        protected void NotifyResumed(TSession session)
        {
            session.NotifyResumed();
            Resumed?.Invoke(session);
        }

        /// <summary>把异常交给 Error 订阅方；没有订阅者时静默丢弃。</summary>
        protected void ReportError(Exception error) => Error?.Invoke(error);

        /// <summary>派生端点处理会话转入挂起：记录状态并可能通知业务。</summary>
        /// <param name="session">刚挂起的会话。</param>
        protected abstract void HandleSuspension(TSession session);

        /// <summary>派生端点在会话永久结束后清理自身的会话索引。</summary>
        /// <param name="session">已结束的会话。</param>
        protected abstract void Forget(TSession session);

        /// <summary>派生端点停止监听或停止拨号逻辑；由 <see cref="StopRun"/> 调用。</summary>
        protected abstract void StopCore();

        /// <summary>本端点交付的会话恢复窗口长度（毫秒），构造时固定。</summary>
        protected readonly int retentionMs;

        /// <summary>创建端点并固定恢复窗口。</summary>
        /// <param name="retentionMilliseconds">会话断线后的保留时长，必须为正数。</param>
        protected RpcPeer(int retentionMilliseconds)
        {
            if (retentionMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(retentionMilliseconds));
            retentionMs = retentionMilliseconds;
        }
        /// <summary>端点在宿主线程交付已完成的网络操作。交付前负责 socket 的超时、异常和退出清理。</summary>
        private protected void WaitForSocket(IDisposable socket, Task work, Action success, Action<Exception> failure)
        {
            pendingSockets.Add(socket);
            EnqueueCompletion(work, HandshakeTimeoutMilliseconds, () =>
            {
                pendingSockets.Remove(socket);
                success();
            }, error =>
            {
                pendingSockets.Remove(socket);
                socket.Dispose();
                failure?.Invoke(error);
            });
        }

        /// <summary>登记强类型调用结果。任务完成后，由宿主线程派发一次成功或失败回调。</summary>
        public void OnResult<TResult>(Task<TResult> call, Action<TResult> completed, Action<Exception> failed = null)
        {
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            Watch(call, () => completed(call.GetAwaiter().GetResult()), failed);
        }

        /// <summary>登记无返回值调用；取消与异常均交给失败回调或 Error。</summary>
        public void OnResult(Task call, Action completed, Action<Exception> failed = null) =>
            Watch(call, completed, failed);

        /// <summary>将任务加入待派发队列，仅在任务已完成时读取结果。</summary>
        private void Watch(Task call, Action completed, Action<Exception> failed)
        {
            EnsureActive();
            if (call == null || completed == null)
                throw new ArgumentNullException(call == null ? nameof(call) : nameof(completed));
            EnqueueCompletion(call, Timeout.Infinite, completed, error => (failed ?? Error)?.Invoke(error));
        }

        /// <summary>任务完成或握手超时后投递一次回调。停止端点时取消尚未交付的操作。</summary>
        private async void EnqueueCompletion(Task call, int timeoutMs, Action completed, Action<Exception> failed)
        {
            var token = RunToken;
            // 即使超时或停止先发生，也要观察稍后才失败的网络任务。
            _ = call.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
            var timeout = Task.Delay(timeoutMs, wake.Token);
            var finished = await Task.WhenAny(call, timeout).ConfigureAwait(false);
            wake.Cancel();
            if (token.IsCancellationRequested) return;
            try
            {
                if (finished != call) throw new TimeoutException("会话握手超时。");
                call.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                PostEvent(() => failed(error), token);
                return;
            }
            PostEvent(completed, token);
        }

        /// <summary>只将就绪事件投递到所属宿主，旧运行期间的事件在 Stop 后自动失效。</summary>
        protected void PostEvent(Action deliver, CancellationToken token)
        {
            if (token.IsCancellationRequested) return;
            void DeliverIfActive()
            {
                if (!token.IsCancellationRequested) deliver();
            }
            if (PostToHost != null) PostToHost(DeliverIfActive);
            else lock (ready)
            {
                if (!token.IsCancellationRequested) ready.Enqueue(DeliverIfActive);
            }
        }

        /// <summary>订阅已发布会话的状态变化，挂起或关闭时唤醒宿主。</summary>
        protected void TrackSession(TSession session)
        {
            var token = RunToken;
            sessions.Add(session);
            void Changed() => PostEvent(() =>
            {
                if (session.Closed.IsCompleted)
                {
                    if (!sessions.Remove(session)) return;
                    session.Lifetime.Changed -= Changed;
                    Forget(session);
                    session.NotifyClosed();
                    Disconnected?.Invoke(session, session.Closed.Result);
                }
                else if (session.IsSuspended) HandleSuspension(session);
            }, token);
            session.Lifetime.Changed += Changed;
            if (session.IsSuspended || session.Closed.IsCompleted) Changed();
        }

        /// <summary>独立端点在调用线程交付已就绪的事件，Unity 管理器直接消费自己的队列。</summary>
        public void Poll()
        {
            EnsureActive();
            if (polling) throw new InvalidOperationException("Poll is already running.");
            polling = true;
            try
            {
                int count;
                lock (ready) count = ready.Count;
                while (count-- > 0)
                {
                    Action deliver;
                    lock (ready)
                    {
                        if (ready.Count == 0) break;
                        deliver = ready.Dequeue();
                    }
                    deliver();
                }
            }
            finally { polling = false; }
        }

        /// <summary>同步停止监听，关闭握手中的套接字及所有会话，并丢弃待执行的回调。可重复调用。</summary>
        public void Stop()
        {
            if (!disposed) StopRun();
        }

        private void StopRun()
        {
            Generation++;
            runLifetime.Cancel();
            runLifetime.Dispose();
            if (!disposed) runLifetime = new CancellationTokenSource();
            StopCore();
            foreach (var socket in pendingSockets) socket.Dispose();
            var closingSessions = sessions.ToArray();
            foreach (var session in closingSessions) session.Dispose();
            pendingSockets.Clear();
            sessions.Clear();
            lock (ready) ready.Clear();
            // Stop 会撤销队列中待交付的事件，在退出宿主前补交永久关闭通知。
            foreach (var session in closingSessions) session.NotifyClosed();
        }

        /// <summary>永久释放端点，解除宿主和事件订阅。释放后不能再次启动。</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Released?.Invoke(this);
            Released = null;
            StopRun();
            Suspended = null;
            Resumed = null;
            Connected = null;
            Disconnected = null;
            Error = null;
        }

        /// <summary>在端点释放后拒绝新操作。</summary>
        protected void EnsureActive()
        {
            if (disposed) throw new ObjectDisposedException(nameof(RpcPeer<TSession>));
        }
    }
}
