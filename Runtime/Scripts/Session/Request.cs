using System;
using System.Buffers.Binary;
using System.IO;
using MemoryPack;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 无返回值方法的占位返回类型。
    /// 生成的代理在接口方法返回 Task（而非 Task&lt;T&gt;）时使用它，
    /// 这样响应正文可以为空，客户端也无需反序列化。
    /// </summary>
    public readonly struct RpcUnit { }

    /// <summary>
    /// 一次 RPC 请求的强类型视图：方法编号、关联编号与业务参数。
    /// 请求正文在线路上是 MethodId(8) + CallId(8) + MemoryPack 参数，
    /// 这个结构体只在本地传递已解码的数据。
    /// </summary>
    /// <typeparam name="T">参数类型：代理侧是生成的 DTO，接收侧是只读字节片段。</typeparam>
    public readonly struct Request<T>
    {
        /// <summary>目标方法编号，服务端按它查注册表。</summary>
        public readonly ulong MethodId;

        /// <summary>本次调用的关联编号，响应与取消帧都用它匹配。</summary>
        public readonly long CallId;

        /// <summary>业务参数；接收侧为未反序列化的 MemoryPack 字节片段。</summary>
        public readonly T Data;

        /// <summary>构造一个请求描述；不分配 CallId，由发送方决定编号。</summary>
        /// <param name="methodId">目标方法编号。</param>
        /// <param name="callId">调用关联编号。</param>
        /// <param name="data">参数数据。</param>
        public Request(ulong methodId, long callId, T data)
        {
            MethodId = methodId;
            CallId = callId;
            Data = data;
        }
    }

    /// <summary>
    /// 线路格式的编码与解码工具：把操作码、操作前缀和正文拼成完整消息包，
    /// 并按协议约定的大端字节序读写 MethodId / CallId。
    /// 这些方法被 Session、握手逻辑和测试共用，不对外公开。
    /// </summary>
    internal static class RpcWire
    {
        /// <summary>读到的帧：类型编号 + payload。</summary>
        public readonly struct Frame
        {
            /// <summary>保存已拆出的操作码与正文，正文不包含操作码本身。</summary>
            /// <param name="op">一字节操作码。</param>
            /// <param name="payload">操作码之后的正文。</param>
            public Frame(CmdOp op, byte[] payload)
            {
                Op = op;
                Payload = payload;
            }

            /// <summary>单字节操作码。</summary>
            public CmdOp Op { get; }

            /// <summary>消息体字节。</summary>
            public byte[] Payload { get; }
        }

        /// <summary>
        /// 把操作码、操作专属前缀和正文组装为一个完整消息包：
        /// <c>[CmdOp:1B][prefix:N][payload:M]</c>。TCP 帧头由分帧层再加，不在这里处理。
        /// </summary>
        /// <param name="op">一字节操作码。</param>
        /// <param name="payload">业务正文，可为 null。</param>
        /// <param name="prefix">操作专属前缀，可为 null（例如 Ping/Pong 没有前缀）。</param>
        /// <returns>可直接交给 <see cref="ConnectionBase.SendAsync"/> 的消息包。</returns>
        internal static byte[] Packet(CmdOp op, byte[] payload, byte[] prefix = null)
        {
            int prefixLength = prefix?.Length ?? 0;
            var packet = new byte[checked(1 + prefixLength + (payload?.Length ?? 0))];
            packet[0] = (byte)op;
            prefix?.CopyTo(packet, 1);
            payload?.CopyTo(packet, 1 + prefixLength);
            return packet;
        }

        /// <summary>在连接上发送一个带前缀的消息包；供 Session 与心跳共用。</summary>
        internal static Task SendAsync(this ConnectionBase connection, CmdOp op, byte[] payload,
            CancellationToken ct = default, byte[] prefix = null) => connection.SendAsync(Packet(op, payload, prefix), ct);

        /// <summary>
        /// 构造 RpcRequest 的 16 字节前缀：MethodId(8, 大端) + CallId(8, 大端)。
        /// </summary>
        /// <param name="method">目标方法编号。</param>
        /// <param name="call">本次调用的关联编号。</param>
        internal static byte[] RequestPrefix(ulong method, long call)
        {
            var prefix = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(prefix, method);
            BinaryPrimitives.WriteInt64BigEndian(prefix.AsSpan(8), call);
            return prefix;
        }

        /// <summary>
        /// 从 RpcRequest 正文中解出方法编号、CallId 和剩余参数片段。
        /// 少于 16 字节说明对端发送了不完整的请求，直接抛出以便关闭连接。
        /// </summary>
        /// <param name="frame">RpcRequest 的 payload（不含操作码）。</param>
        internal static Request<ReadOnlyMemory<byte>> ReadRequest(ReadOnlyMemory<byte> frame)
        {
            if (frame.Length < 16) throw new InvalidDataException("Incomplete request prefix.");
            
            return new Request<ReadOnlyMemory<byte>>
            (
                BinaryPrimitives.ReadUInt64BigEndian(frame.Span),
                BinaryPrimitives.ReadInt64BigEndian(frame.Span.Slice(8)), 
                frame.Slice(16)
                );
        }

        /// <summary>
        /// 构造 CallId 前缀。响应必须带状态字节（9 字节），取消帧不带状态（8 字节）。
        /// </summary>
        /// <param name="id">本次调用的关联编号。</param>
        /// <param name="success">响应状态；为 null 表示这是取消帧，不写状态字节。</param>
        internal static byte[] CallPrefix(long id, bool? success = null)
        {
            var prefix = new byte[success.HasValue ? 9 : 8];
            BinaryPrimitives.WriteInt64BigEndian(prefix, id);
            if (success.HasValue) prefix[8] = success.Value ? (byte)1 : (byte)0;
            return prefix;
        }

        /// <summary>
        /// MemoryPack 序列化封装：无返回值的 <see cref="RpcUnit"/> 编码为空正文，
        /// 避免无意义的一次序列化；其它类型交给 MemoryPack 处理。
        /// </summary>
        /// <typeparam name="T">正文类型。</typeparam>
        /// <param name="value">要编码的值。</param>
        internal static byte[] Encode<T>(T value) =>
            typeof(T) == typeof(RpcUnit) ? Array.Empty<byte>() : MemoryPackSerializer.Serialize(value);
    }
}
