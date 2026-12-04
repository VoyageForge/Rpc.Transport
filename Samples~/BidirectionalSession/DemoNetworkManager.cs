using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;
using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>为示例服务端登记入站会话类型及握手应答。</summary>
    public sealed class DemoNetworkManager : TcpRpcServerHost
    {
        public const string GameSessionKind = "game";

        protected override void ConfigureSessions(RpcServer server)
        {
            server.RegisterSession<ServerSession, ServerHello>(GameSessionKind, new ServerHello { Name = "示例服务端" });
        }

    }
}
