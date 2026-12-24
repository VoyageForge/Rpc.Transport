using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>把握手和异步完成回调送往 Unity、串行调度器或手动 Poll 队列。</summary>
    internal sealed class RpcEventQueue
    {
        internal static Action<IDisposable, RpcEventQueue> AttachHost;
        internal event Action<IDisposable> Released;
        internal Action<Action> PostToHost { get; set; }
        internal Func<Func<Task<byte[]>>, CancellationToken, Task<byte[]>> DispatchOnMainThread { get; set; }

        private readonly Queue<Action> ready = new Queue<Action>();
        private readonly HashSet<IDisposable> pendingSockets = new HashSet<IDisposable>();
        private CancellationTokenSource runLifetime = new CancellationTokenSource();
        private bool polling;
        internal object Gate { get; } = new object();
        internal bool IsBackground { get; private set; }
        internal bool Disposed { get; private set; }
        internal int PendingCount => pendingSockets.Count;
        internal CancellationToken RunToken => runLifetime.Token;
        internal long Generation { get; private set; }

        internal void EnsureUnityDispatcher()
        {
            if (PostToHost == null || DispatchOnMainThread == null)
                throw new InvalidOperationException(
                    "Unity Player 创建 RPC 客户端失败，RpcUnityDispatcher 尚未接入。" +
                    "请在 SubsystemRegistration 完成后创建客户端（如 Awake 或 Start），" +
                    "并检查 Player 构建（含 IL2CPP）是否裁掉了 VoyageForge.Rpc.Transport.Unity.dll。");
        }

        // 非 Unity 宿主按事件唤醒，无须创建常驻轮询线程。
        internal void UseAutomaticDispatch()
        {
            if (PostToHost != null) return;
            IsBackground = true;
            var scheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default).ExclusiveScheduler;
            PostToHost = action => Task.Factory.StartNew(() =>
            {
                lock (Gate) action();
            }, CancellationToken.None, TaskCreationOptions.None, scheduler);
        }

        /// <summary>每个握手等待阶段默认允许 15 秒。</summary>
        internal const int DefaultHandshakeTimeoutMilliseconds = 15000;

        private int handshakeTimeoutMilliseconds = DefaultHandshakeTimeoutMilliseconds;

        /// <summary>每次开始等待握手时读取，单位毫秒。已开始的等待沿用原期限。</summary>
        internal int HandshakeTimeoutMilliseconds
        {
            get => handshakeTimeoutMilliseconds;
            set
            {
                if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value), "握手超时必须大于零。");
                handshakeTimeoutMilliseconds = value;
            }
        }

        /// <summary>端点在宿主线程交付已完成的网络操作。交付前负责 socket 的超时、异常和退出清理。</summary>
        internal void WaitForSocket(IDisposable socket, Task work, Action success, Action<Exception> failure)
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

        /// <summary>将任务加入待派发队列，仅在任务已完成时读取结果。</summary>
        internal void Watch(Task call, Action completed, Action<Exception> failed)
        {
            EnsureActive();
            if (call == null || completed == null)
                throw new ArgumentNullException(call == null ? nameof(call) : nameof(completed));
            EnqueueCompletion(call, Timeout.Infinite, completed, failed);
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
        internal void PostEvent(Action deliver, CancellationToken token)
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

        // 订阅后重新检查，兼顾握手刚完成就断线的情况。
        internal void Track(Session session, Action suspended, Action closed)
        {
            var token = RunToken;
            void Changed() => PostEvent(() =>
            {
                if (session.Closed.IsCompleted)
                {
                    session.Changed -= Changed;
                    closed();
                }
                else if (session.IsSuspended) suspended();
            }, token);
            session.Changed += Changed;
            if (session.IsSuspended || session.Closed.IsCompleted) Changed();
        }

        /// <summary>独立端点在调用线程交付已就绪的事件，Unity 管理器直接消费自己的队列。</summary>
        internal void Poll()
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

        internal void Stop(IDisposable owner, Action release, bool dispose)
        {
            // 自动调度下，调用方可以从另一个线程同步关闭监听器。
            lock (Gate)
            {
                if (Disposed) return;
                if (dispose)
                {
                    Disposed = true;
                    Released?.Invoke(owner);
                    Released = null;
                }
                Generation++;
                runLifetime.Cancel();
                runLifetime.Dispose();
                if (!dispose) runLifetime = new CancellationTokenSource();
                foreach (var socket in pendingSockets) socket.Dispose();
                pendingSockets.Clear();
                lock (ready) ready.Clear();
                release();
            }
        }

        internal void EnsureActive()
        {
            if (Disposed) throw new ObjectDisposedException("RPC endpoint");
        }
    }
}
