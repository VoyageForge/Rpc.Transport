using System;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        private bool _closing;
        private bool _peerClosing;
        private Task<bool> _closeTask;
        private TaskCompletionSource<bool> _acknowledged;
        internal Func<Task> ResumeClient;
        internal object DialOwner;

        /// <summary>客户端是否在意外断线后自动拨号。默认关闭，手动恢复独立于此开关。</summary>
        public bool AutoReconnect
        {
            get => _autoReconnect;
            set
            {
                _autoReconnect = value;
                if (value && IsSuspended && ResumeClient != null) StateChanged?.Invoke();
            }
        }
        private volatile bool _autoReconnect;

        /// <summary>最近一次进入恢复窗口的传输断开原因；尚未挂起时为 null。</summary>
        public string LastSuspensionReason { get; private set; }

        /// <summary>首次连接就绪，此时可以调用远端接口。</summary>
        public event Action Connected;
        /// <summary>连接中断，原会话进入恢复窗口。</summary>
        public event Action Suspended;
        /// <summary>客户端开始一次恢复握手，手动及自动拨号共用此事件。</summary>
        public event Action Reconnecting;
        /// <summary>本次恢复尝试失败。是否永久结束以 Closed 为准。</summary>
        public event Action<Exception> ReconnectFailed;
        /// <summary>原实例已绑定新连接，可以继续收发 RPC。</summary>
        public event Action Resumed;
        /// <summary>逻辑会话永久结束，只通知一次。Closed 任务提供相同原因。</summary>
        public event Action<string> Terminated;

        /// <summary>首次就绪时初始化需要网络连接的业务。</summary>
        protected virtual void OnConnected() { }
        /// <summary>暂时掉线时暂停业务；保留恢复所需的实例状态。</summary>
        protected virtual void OnSuspended() { }
        /// <summary>客户端每次开始恢复原会话时调用。</summary>
        protected virtual void OnReconnecting() { }
        /// <summary>客户端恢复握手失败时调用，参数保留具体失败原因。</summary>
        protected virtual void OnReconnectFailed(Exception error) { }
        /// <summary>恢复成功后重新启用原会话的业务。</summary>
        protected virtual void OnResumed() { }
        /// <summary>永久关闭后释放本实例持有的业务资源。</summary>
        protected virtual void OnClosed(string reason) { }

        internal void NotifyConnected() => DispatchLifecycle(() => Notify(OnConnected, Connected));
        internal void NotifySuspended() => DispatchLifecycle(() => Notify(OnSuspended, Suspended));
        internal void NotifyReconnecting() => DispatchLifecycle(() => Notify(OnReconnecting, Reconnecting));
        internal void NotifyReconnectFailed(Exception error) => DispatchLifecycle(() => Notify(OnReconnectFailed, ReconnectFailed, error));
        internal void NotifyResumed() => DispatchLifecycle(() => Notify(OnResumed, Resumed));

        // 已交付会话由端点在宿主线程通知；直接 Attach 或未连接的实例使用创建时的上下文。
        private readonly SynchronizationContext creationContext = SynchronizationContext.Current;
        private bool hostDeliversClose;
        private readonly Queue<Action> lifecycleNotifications = new Queue<Action>();
        private bool deliveringLifecycle;
        private bool closeDelivered;

        internal void NotifyClosed()
        {
            DispatchLifecycle(() => Notify(OnClosed, Terminated, Closed.GetAwaiter().GetResult()), terminal: true);
        }

        // 回调允许立即 Stop/Dispose。先完成当前阶段的全部监听，再交付重入产生的终态。
        private void DispatchLifecycle(Action notification, bool terminal = false)
        {
            lock (lifecycleNotifications)
            {
                if (closeDelivered) return;
                closeDelivered = terminal;
                lifecycleNotifications.Enqueue(notification);
                if (deliveringLifecycle) return;
                deliveringLifecycle = true;
            }
            while (true)
            {
                lock (lifecycleNotifications)
                {
                    if (lifecycleNotifications.Count == 0)
                    {
                        deliveringLifecycle = false;
                        return;
                    }
                    notification = lifecycleNotifications.Dequeue();
                }
                notification();
            }
        }

        private void DeliverUnhostedClose()
        {
            if (hostDeliversClose) return;
            if (creationContext != null && (creationContext != SynchronizationContext.Current || Monitor.IsEntered(_connectionGate)))
                creationContext.Post(_ => NotifyClosed(), null);
            else if (Monitor.IsEntered(_connectionGate))
                ThreadPool.QueueUserWorkItem(_ => NotifyClosed());
            else NotifyClosed();
        }

        // 生命周期观察者的异常不应改变握手结果、阻断其他监听者或跳过资源释放。
        private static void Notify(Action hook, Action listeners)
        {
            try { hook(); }
            catch (Exception e) { System.Diagnostics.Trace.TraceError(e.ToString()); }
            if (listeners == null) return;
            foreach (Action listener in listeners.GetInvocationList())
            {
                try { listener(); }
                catch (Exception e) { System.Diagnostics.Trace.TraceError(e.ToString()); }
            }
        }

        private static void Notify<T>(Action<T> hook, Action<T> listeners, T value)
        {
            try { hook(value); }
            catch (Exception e) { System.Diagnostics.Trace.TraceError(e.ToString()); }
            if (listeners == null) return;
            foreach (Action<T> listener in listeners.GetInvocationList())
            {
                try { listener(value); }
                catch (Exception e) { System.Diagnostics.Trace.TraceError(e.ToString()); }
            }
        }

        /// <summary>主动连接时提交给服务端的稳定路由名。使用 Session.ConnectAsync 的派生类需要指定。</summary>
        public virtual string SessionKind => null;

        /// <summary>用原凭据和介绍立即尝试恢复挂起的客户端会话，成功后仍使用本实例。</summary>
        public Task ReconnectAsync()
        {
            var resume = ResumeClient;
            if (!IsSuspended || resume == null)
                throw new InvalidOperationException("只有挂起的客户端会话可以发起恢复。");
            return resume();
        }

        /// <summary>请求双方结束会话。收到对端确认返回 true，未连接、连接中断或两秒内未确认返回 false。</summary>
        public Task<bool> CloseAsync()
        {
            lock (_connectionGate)
            {
                if (_closeTask != null) return _closeTask;
                if (_disposed || _closing || _connection == null)
                {
                    Terminate("CONNECTION_CLOSED");
                    return Task.FromResult(false);
                }
                _closing = true;
                _acknowledged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _closeTask = FinishCloseAsync(_connection, _acknowledged.Task);
            }
        }

        private async Task<bool> FinishCloseAsync(ConnectionBase connection, Task<bool> ack)
        {
            try
            {
                var deadline = Task.Delay(2000);
                var sent = SendControlAsync(connection, CmdOp.SessionClose);
                if (await Task.WhenAny(sent, deadline).ConfigureAwait(false) != sent || !await sent.ConfigureAwait(false)) return false;
                return await Task.WhenAny(ack, deadline).ConfigureAwait(false) == ack && await ack.ConfigureAwait(false);
            }
            finally { Terminate("CONNECTION_CLOSED"); }
        }

        // 关闭期间的网络故障按“未确认”处理。超时关闭底层连接后也会观察迟到的写异常。
        private static async Task<bool> SendControlAsync(ConnectionBase connection, CmdOp op)
        {
            try { await connection.SendAsync(op, null).ConfigureAwait(false); return true; }
            catch (Exception) { return false; }
        }

        /// <summary>只接受当前物理连接上的关闭握手，旧连接不能终止已恢复的会话。</summary>
        internal async Task ReceiveCloseAsync(ConnectionBase connection, CmdOp op)
        {
            lock (_connectionGate)
            {
                if (_disposed || _connection != connection) return;
                if (op == CmdOp.SessionClosed)
                {
                    _acknowledged?.TrySetResult(true);
                    return;
                }
                _closing = true;
                _peerClosing = true;
            }
            try
            {
                var reply = SendControlAsync(connection, CmdOp.SessionClosed);
                await Task.WhenAny(reply, Task.Delay(2000)).ConfigureAwait(false);
                // 两端同时发起关闭时，对端的关闭请求也表明它已进入终态。
                _acknowledged?.TrySetResult(true);
            }
            finally { Terminate("PEER_CLOSED"); }
        }
    }
}
