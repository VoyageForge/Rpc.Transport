using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>让业务已创建的客户端 Session 通过标准 TCP 握手接入，端点随 Session 一起释放。</summary>
    public static class TcpSessionExtensions
    {
        public static Task ConnectAsync(this Session session, IPEndPoint address, CancellationToken ct = default)
            => ConnectCore(session, ct, (client, ok, fail) => client.Start(address, ok, fail));

        public static Task ConnectAsync<THello>(this Session session, IPEndPoint address, THello hello,
            CancellationToken ct = default) where THello : Hello
            => ConnectCore(session, ct, (client, ok, fail) => client.Start(address, hello, ok, fail));

        public static Task ConnectAsync(this Session session, string ip, int port, CancellationToken ct = default)
            => session.ConnectAsync(new IPEndPoint(IPAddress.Parse(ip), port), ct);

        private static async Task ConnectCore(Session session, CancellationToken ct,
            Action<TcpRpcClient<Session>, Action<Session>, Action<Exception>> start)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            ct.ThrowIfCancellationRequested();
            if (session.Closed.IsCompleted || session.IsConnected || session.IsSuspended)
                throw new InvalidOperationException("只有尚未连接的新会话可以拨号。");

            var client = new TcpRpcClient<Session>(session.SessionKind, () => session) { CallerOwnsCandidate = true };
            if (Interlocked.CompareExchange(ref session.DialOwner, client, null) != null)
            {
                client.Dispose();
                throw new InvalidOperationException("当前会话已有拨号端点。");
            }
            // Unity 使用宿主主线程。无宿主时，用串行调度器交付端点事件，无需调用方轮询。
            if (client.PostToHost == null)
            {
                var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
                client.PostToHost = action => Task.Factory.StartNew(action, CancellationToken.None,
                    TaskCreationOptions.None, scheduler);
            }
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Release()
            {
                session.StateChanged -= SessionChanged;
                client.Released -= OnReleased;
                client.Dispose();
                Interlocked.CompareExchange(ref session.DialOwner, null, client);
            }
            void OnReleased(IDisposable _)
            {
                session.StateChanged -= SessionChanged;
                Interlocked.CompareExchange(ref session.DialOwner, null, client);
                done.TrySetCanceled();
            }
            void SessionChanged()
            {
                if (session.Closed.IsCompleted)
                {
                    done.TrySetException(new ObjectDisposedException(nameof(Session)));
                    client.PostToHost(Release);
                }
            }
            client.Released += OnReleased;
            session.StateChanged += SessionChanged;
            // 首次连接成功后，调用方的取消令牌不再拥有会话。
            void Cancel()
            {
                client.PostToHost(() =>
                {
                    if (done.Task.IsCompleted) return;
                    Release();
                    done.TrySetCanceled();
                });
            }
            using var cancellation = ct.Register(Cancel);

            client.PostToHost(() =>
            {
                if (done.Task.IsCompleted || session.Closed.IsCompleted || ct.IsCancellationRequested)
                {
                    Release();
                    done.TrySetCanceled();
                    return;
                }
                void Failed(Exception error)
                {
                    Release();
                    done.TrySetException(error);
                }
                try { start(client, _ => done.TrySetResult(true), Failed); }
                catch (Exception error) { Failed(error); }
            });
            await done.Task.ConfigureAwait(false);
        }
    }
}
