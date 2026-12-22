using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Clients
{
    public abstract partial class RpcClient<TSession>
    {
        private IPEndPoint remoteAddress;
        private byte[] ticket;
        private byte[] initialHello;
        private ConnectionBase attempt;
        private bool announced;
        private const int InitialDelayMs = 250;
        private int retryDelayMs = InitialDelayMs;
        private CancellationTokenSource delay;

        // 与自动恢复共用同一宿主队列和同一在途连接，避免手动与自动拨号争夺凭据。
        private async Task ResumeAsync(TSession session)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var token = Events.RunToken;
            using var stopped = token.Register(() => done.TrySetCanceled());
            void Ended()
            {
                if (session.Closed.IsCompleted)
                    done.TrySetException(new IOException("会话已结束。"));
            }
            session.Changed += Ended;
            try
            {
                Ended();
                Events.PostEvent(() =>
                {
                    try
                    {
                        if (CurrentSession != session || !session.IsSuspended || attempt != null)
                            throw new InvalidOperationException("当前没有可恢复的挂起会话，或已有握手在途。");
                        OpenSession(remoteAddress, ticket, session, _ => done.TrySetResult(true),
                            error => done.TrySetException(error), initialHello);
                    }
                    catch (Exception error) { done.TrySetException(error); }
                }, token);
                await done.Task.ConfigureAwait(false);
            }
            finally { session.Changed -= Ended; }
        }

        private void AnnounceSuspension(TSession session)
        {
            if (announced) return;
            announced = true;
            session.NotifySuspended();
            Suspended?.Invoke(session);
        }

        private void OnSuspended(TSession session)
        {
            if (session != CurrentSession || !session.IsSuspended) return;
            AnnounceSuspension(session);
            // 挂起回调可以主动重连、关闭会话或停止端点。
            if (session == CurrentSession && session.AutoReconnect && session.IsSuspended && attempt == null && delay == null)
                OpenSession(remoteAddress, ticket, session, null, null, initialHello);
        }

        private void RetryAfterFailure(TSession session)
        {
            session.CancelResume();
            if (session != CurrentSession) return;
            attempt = null;
            if (!session.AutoReconnect || !session.IsSuspended) return;
            CancelDelay();
            delay = CancellationTokenSource.CreateLinkedTokenSource(Events.RunToken);
            _ = WaitToRetryAsync(session, retryDelayMs, delay.Token);
            retryDelayMs = Math.Min(retryDelayMs * 2, 4000);
        }

        private async Task WaitToRetryAsync(TSession session, int delayMs, CancellationToken token)
        {
            try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            Events.PostEvent(() =>
            {
                CancelDelay();
                OnSuspended(session);
            }, token);
        }

        private void CancelDelay()
        {
            delay?.Cancel();
            delay?.Dispose();
            delay = null;
        }

        private void Forget(TSession session)
        {
            if (CurrentSession != session) return;
            StopCore();
            Disconnected?.Invoke(session, session.Closed.Result);
        }

        private void StopCore()
        {
            CancelDelay();
            attempt?.Dispose();
            attempt = null;
            var session = CurrentSession;
            CurrentSession = null;
            remoteAddress = null;
            ticket = initialHello = null;
            session?.Dispose();
            session?.NotifyClosed();
        }
    }
}
