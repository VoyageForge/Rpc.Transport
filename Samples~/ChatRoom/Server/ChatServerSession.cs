using System;
using System.Linq;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    [RpcApi(typeof(IChatInboxApi))]
    [RpcControllerBinding(typeof(RoomController))]
    public sealed partial class ChatServerSession : Session<ChatHello>
    {
        internal RoomDirectory Directory { get; set; }
        internal int RoomId { get; set; }
        internal string Nickname { get; private set; }

        protected override void OnSessionCreated(ChatHello hello)
        {
            Nickname = RoomDirectory.ValidateText(hello.DisplayName, 24, "昵称");
        }
    }

    /// <summary>每条入站调用在主线程开始。发送者与所属房间均取自当前服务端会话。</summary>
    public sealed partial class RoomController : MainThreadRpcControllerBase, IChatRoomsApi
    {
        private ChatServerSession Peer => (ChatServerSession)Session;

        public Task<RoomPage> ListAsync(int page) => Task.FromResult(Peer.Directory.List(page));
        public Task<RoomInfo> CreateAsync(string name) => Task.FromResult(Peer.Directory.Create(name));
        public Task<RoomInfo> JoinAsync(int roomId) => Task.FromResult(Peer.Directory.Join(Peer, roomId));

        public Task SendAsync(string text)
        {
            if (Peer.RoomId == 0) throw new InvalidOperationException("请先加入房间。");
            string message = RoomDirectory.ValidateText(text, 400, "消息");
            var roomId = Peer.RoomId;
            var sender = Peer.Nickname;
            // 发起回调前对房间成员取快照，等待期间其他客户端仍可切换房间或断开。
            var deliveries = Peer.Directory.Members(roomId).Select(member =>
                DeliverAsync(member, roomId, sender, message)).ToArray();
            return Task.WhenAll(deliveries);
        }

        private static async Task DeliverAsync(ChatServerSession member, int roomId, string sender, string message)
        {
            try { await member.Remote<IChatInboxApi>().ReceiveAsync(roomId, sender, message); }
            catch (Exception) when (!member.IsConnected) { } // 已离线的接收者不影响其余成员。
        }
    }
}
