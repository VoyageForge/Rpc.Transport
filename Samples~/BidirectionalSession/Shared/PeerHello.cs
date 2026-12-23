using MemoryPack;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared
{
    /// <summary>客户端在 SessionOpen 中介绍自己的设备。</summary>
    [MemoryPackable]
    public sealed partial class ClientHello : Hello
    {
        public const string Kind = "game";
        public string DeviceId { get; set; }
    }

    /// <summary>服务端在 SessionReady 中返回的名称。</summary>
    [MemoryPackable]
    public sealed partial class ServerHello : Hello
    {
        public string Name { get; set; }
    }
}
