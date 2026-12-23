using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Samples.Caller;
using VoyageForge.Rpc.Samples.Contracts;

namespace VoyageForge.Rpc.Samples
{
    /// <summary>双方分别接管各自已连接的 TCP 套接字，跳过框架握手。</summary>
    public static class SessionSample
    {
        public static GameSession CreateSession(TcpClient connectedClient)
        {
            var session = new GameSession();
            session.Blackboard["Authenticate"] = new Func<string, string, bool>(
                (userId, token) => !string.IsNullOrWhiteSpace(userId) && !string.IsNullOrWhiteSpace(token));
            session.Attach(connectedClient);
            return session;
        }

        public static Task<string> LoginAsync(GameSession session, string userId, string token, CancellationToken ct)
        {
            return session.Remote<ISessionApi>().LoginAsync(userId, token, ct);
        }
    }
}
