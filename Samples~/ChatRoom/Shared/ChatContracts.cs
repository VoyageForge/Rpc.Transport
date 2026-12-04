using System.Threading.Tasks;
using MemoryPack;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    [MemoryPackable]
    public sealed partial class ChatHello : Hello
    {
        public string DisplayName { get; set; }
    }

    [MemoryPackable]
    public sealed partial class RoomInfo
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public int Page { get; set; }
        public int Online { get; set; }
    }

    [MemoryPackable]
    public sealed partial class RoomPage
    {
        public int Number { get; set; }
        public int PageCount { get; set; }
        public RoomInfo[] Rooms { get; set; }
    }

    [RpcInterface("ChatRooms")]
    public partial interface IChatRoomsApi
    {
        Task<RoomPage> ListAsync(int page);
        Task<RoomInfo> CreateAsync(string name);
        Task<RoomInfo> JoinAsync(int roomId);
        Task SendAsync(string text);
    }

    [RpcInterface("ChatInbox")]
    public partial interface IChatInboxApi
    {
        Task ReceiveAsync(int roomId, string sender, string text);
    }
}
