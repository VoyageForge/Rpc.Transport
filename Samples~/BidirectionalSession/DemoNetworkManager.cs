using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;
using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>在示例服务端接入时选择游戏会话。</summary>
    public sealed class DemoNetworkManager : RpcNetworkManager
    {
        
        
        protected override void ConfigureSessions(RpcServer server)
        {
            server.RegisterSession("game", () => ServerSession.Create());
        }
    }
}
