using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    public static class BidirectionalSessionSample
    {
        public static async Task<string[]> RunAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var server = SampleServer.Start(0);
            using var client = await SampleClient.ConnectAsync(server.LocalEndpoint.Port,
                ct: cancellationToken).ConfigureAwait(false);

            // 登录过程中，服务端通过同一条连接回调客户端的 WelcomeAsync。
            await client.Account.LoginAsync("demo", "sample", cancellationToken).ConfigureAwait(false);
            string profile = await client.Account.GetProfileAsync(cancellationToken).ConfigureAwait(false);
            return new[] { client.Welcome, "当前用户：" + profile };
        }
    }
}
