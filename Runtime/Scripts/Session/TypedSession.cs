using System;
using System.IO;
using MemoryPack;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>声明从对端接收的握手类型，两个方向可以使用不同的 DTO。</summary>
    public abstract class Session<THello> : Session where THello : Hello
    {
        protected Session(RpcControllerRegistry registry = null, int maxFrameBytes = DefaultMaxFrameBytes)
            : base(registry, maxFrameBytes) { }

        /// <summary>首次握手，接管连接前初始化本地业务状态；恢复原实例时跳过。</summary>
        protected abstract void OnSessionCreated(THello payload);

        /// <summary>恢复时允许核对业务身份；拒绝仅结束本次候选连接。</summary>
        protected virtual bool AcceptResumeHello(THello payload) => true;

        internal sealed override void ReceiveHello(ReadOnlySpan<byte> payload, bool resume)
        {
            if (payload.IsEmpty) throw new InvalidDataException("缺少握手业务数据。");
            THello hello = null;
            int consumed = MemoryPackSerializer.Deserialize(payload, ref hello);
            if (hello == null || consumed != payload.Length) throw new InvalidDataException("握手业务数据无效。");
            if (!resume) OnSessionCreated(hello);
            else if (!AcceptResumeHello(hello)) throw new InvalidDataException("恢复握手信息与原会话不符。");
        }
    }
}
