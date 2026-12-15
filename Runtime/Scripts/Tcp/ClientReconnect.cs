using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>一次逻辑会话的客户端恢复记录。宿主线程维护尝试状态，计时结束后回到宿主线程拨号。</summary>
    internal sealed class ClientReconnect<TSession> : IDisposable where TSession : Session
    {
        /// <summary>本地逻辑会话；恢复时沿用同一实例，黑板与代理都不重建。</summary>
        internal TSession Session { get; set; }

        /// <summary>服务端首次握手签发的恢复凭据。</summary>
        internal byte[] Ticket { get; }

        internal byte[] Hello { get; }

        /// <summary>上次成功连接的服务端地址，重试时复用。</summary>
        internal IPEndPoint Address { get; }

        private readonly CancellationToken _runToken;
        private readonly Action<Action, CancellationToken> _post;
        private readonly Action<TSession> _notifySuspended;
        private readonly Action<ClientReconnect<TSession>> _reconnect;

        /// <summary>正在进行的握手连接；完成后清空，避免并发恢复。</summary>
        private ConnectionBase _attempt;
        internal bool IsConnecting => _attempt != null;

        /// <summary>是否已向业务通知过挂起。</summary>
        private bool _announced;

        /// <summary>下一次重试前的等待毫秒数，按指数退避增长到 4 秒。</summary>
        private const int InitialDelayMs = 250;
        private int _retryDelayMs = InitialDelayMs;

        // 每个延迟任务持有自己的取消源。手动恢复或端点关闭时，使已排队的旧回调一起失效。
        private CancellationTokenSource _delay;
        private bool _disposed;

        internal ClientReconnect(IPEndPoint address, byte[] ticket, byte[] hello, CancellationToken runToken,
            Action<Action, CancellationToken> post, Action<TSession> notifySuspended,
            Action<ClientReconnect<TSession>> reconnect)
        {
            Address = address;
            Ticket = ticket;
            Hello = hello;
            _runToken = runToken;
            _post = post;
            _notifySuspended = notifySuspended;
            _reconnect = reconnect;
        }

        /// <summary>首次挂起立即尝试；挂起事件处理器可以主动恢复、关闭会话或停止端点。</summary>
        internal void OnSuspended()
        {
            if (_disposed || !Session.IsSuspended) return;
            AnnounceSuspension();

            // 回调可能已经停止端点或关闭会话，重试前重新检查状态。
            if (!_disposed && Session.AutoReconnect && Session.IsSuspended && !IsConnecting && _delay == null) _reconnect(this);
        }

        // 手动恢复可以早于排队的断开通知。两条路径均保证先公布本次挂起，且仅通知一次。
        internal void AnnounceSuspension()
        {
            if (_announced) return;
            _announced = true;
            _notifySuspended(Session);
        }

        /// <summary>自动或手动恢复共用一个握手位置，显式拨号会取代排队中的重试。</summary>
        internal void BeginAttempt(ConnectionBase socket)
        {
            CancelDelay();
            _attempt = socket;
        }

        /// <summary>清除本次连接尝试，按当前退避间隔安排下次重试，再将后续间隔翻倍，最长 4 秒。</summary>
        internal void RetryAfterFailure()
        {
            Session.Lifetime.CancelResume();
            _attempt = null;
            if (_disposed || !Session.AutoReconnect || !Session.IsSuspended) return;
            CancelDelay();
            _delay = CancellationTokenSource.CreateLinkedTokenSource(_runToken);
            _ = WaitToRetryAsync(_retryDelayMs, _delay.Token);
            _retryDelayMs = Math.Min(_retryDelayMs * 2, 4000);
        }

        private async Task WaitToRetryAsync(int delayMs, CancellationToken token)
        {
            try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            _post(() =>
            {
                CancelDelay();
                OnSuspended();
            }, token);
        }

        /// <summary>握手成功后，连接已由原会话接管，下一次挂起重新从初始间隔开始。</summary>
        internal void Connected()
        {
            _attempt = null;
            _announced = false;
            _retryDelayMs = InitialDelayMs;
        }

        /// <summary>服务端明确拒绝原凭据时，结束原会话并停止重试。</summary>
        internal void Reject()
        {
            _attempt = null;
            Session.Lifetime.Terminate("RESUME_REJECTED");
        }

        private void CancelDelay()
        {
            _delay?.Cancel();
            _delay?.Dispose();
            _delay = null;
        }

        /// <summary>会话结束或端点停止时，取消延迟并关闭尚未交付的握手连接。</summary>
        public void Dispose()
        {
            _disposed = true;
            CancelDelay();
            _attempt?.Dispose();
            _attempt = null;
        }
    }
}
