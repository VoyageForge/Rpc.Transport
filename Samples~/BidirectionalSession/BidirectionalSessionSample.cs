using System.Net;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>独立运行的一次性调用示例，双方直接接管已连接的 TCP socket。</summary>
    public static class BidirectionalSessionSample
    {
        public static async Task<string[]> RunAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listener = SampleServer.Listen();
            try
            {
                // TCP 建连后两端直接接管 socket。场景中的可恢复会话另由端点处理 SessionOpen。
                using (var client = await SampleClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint)
                           .ConfigureAwait(false))
                using (var server = await SampleServer.AcceptAsync(listener).ConfigureAwait(false))
                    return await SampleClient.RunAsync(client, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}