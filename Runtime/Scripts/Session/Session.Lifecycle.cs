using System;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        /// <summary>逻辑会话的当前状态。重连期间仍在原恢复窗口内。</summary>
        public RpcSessionState State => Lifetime.State;
        public ConnectionBase Connection => Lifetime.Channel?.Connection;
        public bool IsConnected => Connection != null;
        public bool IsSuspended => Lifetime.IsSuspended;
        public Task<string> Closed => Lifetime.Closed;
        public string LastSuspensionReason => Lifetime.LastSuspensionReason;

        /// <summary>客户端的恢复凭据，请勿记录到日志。</summary>
        public string ReconnectKey => Lifetime.ReconnectKey;

        /// <summary>断线后是否自动重连，默认关闭。</summary>
        public bool AutoReconnect
        {
            get => Lifetime.AutoReconnect;
            set => Lifetime.AutoReconnect = value;
        }

        /// <summary>主动连接时提交给服务端的稳定路由名。使用 Session.ConnectAsync 的派生类需要指定。</summary>
        public virtual string SessionKind => null;

        /// <summary>临时断开可恢复的会话。</summary>
        public void Suspend() => Lifetime.Suspend();

        /// <summary>用原凭据立即尝试恢复挂起的客户端会话。</summary>
        public Task ReconnectAsync() => Lifetime.ReconnectAsync();

        /// <summary>请求双方结束会话。两秒内收到对端确认返回 true。</summary>
        public Task<bool> CloseAsync() => Lifetime.CloseAsync();

        /// <summary>永久结束本地会话，在线时尽力通知对端。</summary>
        public void Dispose() => Lifetime.Dispose();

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

        internal void DeliverUnhostedClose(bool defer)
        {
            if (creationContext != null && (creationContext != SynchronizationContext.Current || defer))
                creationContext.Post(_ => NotifyClosed(), null);
            else if (defer)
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
    }
}
