using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server
{
    /// <summary>服务端接收账号请求，并可向客户端发送欢迎通知。</summary>
    [RpcApi(typeof(INotificationApi))]
    [RpcControllerBinding(typeof(AccountController))]
    public sealed partial class ServerSession : Session
    {
    }
}