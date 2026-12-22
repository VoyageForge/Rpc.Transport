using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>让业务已创建的客户端 Session 通过标准 TCP 握手接入，端点随 Session 一起释放。</summary>
    public static class TcpSessionExtensions
    {
        /// <summary>创建新的本机会话。生成的客户端直接返回这个实例，握手失败时回收它。</summary>
        public static async Task<TSession> ConnectAsync<TSession>(int port, CancellationToken ct = default)
            where TSession : Session, new()
        {
            var session = new TSession();
            try
            {
                await session.ConnectAsync(port, ct).ConfigureAwait(false);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        public static Task ConnectAsync(this Session session, int port, CancellationToken ct = default)
        {
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            return session.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
        }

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
            if (session.State != RpcSessionState.Created)
                throw new InvalidOperationException("只有尚未连接的新会话可以拨号。");

            var client = new TcpRpcClient<Session>(session.SessionKind, () => session) { CallerOwnsCandidate = true };
            if (!session.TryBeginConnect(client))
            {
                client.Dispose();
                throw new InvalidOperationException("当前会话已有拨号端点。");
            }
            client.Events.UseAutomaticDispatch();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Release()
            {
                session.Changed -= SessionChanged;
                client.Events.Released -= OnReleased;
                client.Dispose();
                session.CancelConnect(client);
            }
            void OnReleased(IDisposable _)
            {
                session.Changed -= SessionChanged;
                session.CancelConnect(client);
                done.TrySetCanceled();
            }
            void SessionChanged()
            {
                if (session.Closed.IsCompleted)
                {
                    done.TrySetException(new ObjectDisposedException(nameof(Session)));
                    client.Events.PostToHost(Release);
                }
            }
            client.Events.Released += OnReleased;
            session.Changed += SessionChanged;
            // 首次连接成功后，调用方的取消令牌不再拥有会话。
            void Cancel()
            {
                client.Events.PostToHost(() =>
                {
                    if (done.Task.IsCompleted) return;
                    Release();
                    done.TrySetCanceled();
                });
            }
            using var cancellation = ct.Register(Cancel);

            client.Events.PostToHost(() =>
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
