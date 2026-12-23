using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client
{
    /// <summary>客户端接收通知，并可向服务端调用账号接口。</summary>
    [RpcApi(typeof(IAccountApi))]
    [RpcControllerBinding(typeof(NotificationController))]
    public sealed partial class ClientSession : Session<ServerHello>
    {
        public override string SessionKind => ClientHello.Kind;
        public IAccountApi Account => Remote<IAccountApi>();
        public string Welcome => Local<NotificationController>().ReadWelcome();

        public string Name { get; private set; }

        protected override void OnSessionCreated(ServerHello payload) => Name = payload.Name;

        protected override bool AcceptResumeHello(ServerHello payload) => Name == payload.Name;
    }
}
