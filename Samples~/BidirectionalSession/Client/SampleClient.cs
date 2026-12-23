using System.Net;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client
{
    public static class SampleClient
    {
        public static async Task<ClientSession> ConnectAsync(int port, string deviceId = "demo-device",
            CancellationToken ct = default)
        {
            var client = new ClientSession { AutoReconnect = true };
            try
            {
                var endpoint = new IPEndPoint(IPAddress.Loopback, port);
                await client.ConnectAsync(endpoint, new ClientHello { DeviceId = deviceId }, ct).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
