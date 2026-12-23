using System;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    [RpcApi(typeof(IChatRoomsApi))]
    [RpcControllerBinding(typeof(InboxController))]
    public sealed partial class ChatClientSession : Session
    {
        public const string Kind = "chat";
        public override string SessionKind => Kind;
        public IChatRoomsApi Rooms => Remote<IChatRoomsApi>();
        public event Action<int, string, string> MessageReceived;
        internal void Deliver(int room, string sender, string text) => MessageReceived?.Invoke(room, sender, text);
    }

    /// <summary>服务端通过同一条 TCP 连接推送消息，在 Unity 主线程交给对应客户端标签页。</summary>
    public sealed partial class InboxController : MainThreadRpcControllerBase, IChatInboxApi
    {
        public Task ReceiveAsync(int roomId, string sender, string text)
        {
            ((ChatClientSession)Session).Deliver(roomId, sender, text);
            return Task.CompletedTask;
        }
    }
}
