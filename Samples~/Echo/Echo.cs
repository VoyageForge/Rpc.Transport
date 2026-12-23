using System.Threading.Tasks;
using VoyageForge.Rpc.Transport;

namespace VoyageForge.Rpc.Samples.Echo
{
    public static class EchoDemo
    {
        public static async Task<string> RunAsync(int port = 0)
        {
            using var server = EchoServer.Start(port);
            using var client = await EchoClient.ConnectAsync(server.LocalEndpoint.Port);
            return await client.EchoAsync("Hello World");
        }
    }

    [RpcInterface]
    public partial interface IEchoApi
    {
        Task<string> EchoAsync(string message);
    }

    public sealed partial class EchoController : RpcControllerBase, IEchoApi
    {
        public Task<string> EchoAsync(string message) => Task.FromResult(message);
    }
}
