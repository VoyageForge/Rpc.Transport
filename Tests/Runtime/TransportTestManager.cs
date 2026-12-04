using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Tests
{
    public sealed class TransportTestManager : TcpRpcServerHost
    {
        public int Created { get; private set; }

        protected override void ConfigureSessions(RpcServer server)
        {
            server.RegisterSession("routing", () => new RoutingServerSession());
            server.RegisterSession("game", () =>
            {
                Created++;
                return new TestSession();
            });
        }

        private sealed class TestSession : Session { public TestSession() : base(null) { } }
    }
}
