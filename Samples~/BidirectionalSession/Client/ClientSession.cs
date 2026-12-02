using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client
{
    /// <summary>客户端接收通知，并可向服务端调用账号接口。</summary>
    [RpcApi(typeof(IAccountApi))]
    [RpcControllerBinding(typeof(NotificationController))]
    public sealed partial class ClientSession : Session
    {
    }
}
