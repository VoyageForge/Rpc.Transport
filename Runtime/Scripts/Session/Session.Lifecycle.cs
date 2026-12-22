using System;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        public ConnectionBase Connection => Channel?.Connection;
        public bool IsConnected => Connection != null;

        /// <summary>主动连接时提交给服务端的路由名。生成的客户端按协议名自动填写。</summary>
        public virtual string SessionKind => null;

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
