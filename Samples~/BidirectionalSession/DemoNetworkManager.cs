using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;
using VoyageForge.Rpc.Transport.Tcp;
using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>为场景的两个端点配置同一会话类型，并由 Unity 生命周期托管端点。</summary>
    public sealed class DemoNetworkManager : RpcNetworkManager
    {
        private const string GameSessionKind = "game";

        protected override void ConfigureSessions(RpcServer server)
        {
            server.RegisterSession(GameSessionKind, () => ServerSession.Create());
        }

        /// <summary>客户端在握手成功后创建本地会话，断线恢复时沿用原实例。</summary>
        public static RpcClient<ClientSession> CreateGameClient() =>
            Instance.CreateClient(GameSessionKind, () => ClientSession.Create());
    }
}
