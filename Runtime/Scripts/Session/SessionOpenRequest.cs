using System;
using MemoryPack;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>创建或恢复会话的握手正文。凭据由服务端签发，首次连接时为空。</summary>
    [MemoryPackable]
    public sealed partial class SessionOpenRequest
    {
        /// <summary>恢复凭据的固定长度（32 字节随机数），服务端首次连接时签发。</summary>
        internal const int KeyBytes = 32;

        /// <summary>握手正文的长度上限，超过说明对端发送了非法数据。</summary>
        internal const int MaxBytes = 1024;

        /// <summary>双方约定的会话类型，由服务端据此选择会话工厂。</summary>
        public string SessionKind { get; set; }

        /// <summary>首次连接为 null，恢复时提交服务端签发的 32 字节凭据。</summary>
        public byte[] ReconnectKey { get; set; }

        /// <summary>拨号端的业务介绍，由会话类型决定具体的 MemoryPack DTO。</summary>
        public byte[] HelloPayload { get; set; }

        /// <summary>校验会话类型：非空且不超过 128 个字符，避免服务端按类型分配资源时失控。</summary>
        /// <param name="kind">对端声明的会话类型。</param>
        internal static void ValidateKind(string kind)
        {
            if (string.IsNullOrWhiteSpace(kind) || kind.Length > 128)
                throw new ArgumentException("会话类型必须为 1 至 128 个字符。", nameof(kind));
        }
        /// <summary>把本对象序列化为 MemoryPack 正文，供 SessionOpen 帧使用。</summary>
        internal byte[] Encode()
        {
            byte[] body = MemoryPackSerializer.Serialize(this);
            // 首次请求预留恢复凭据空间，使相同的 Hello 在恢复时仍能放进握手帧。
            if (body.Length + (ReconnectKey == null ? KeyBytes : 0) > MaxBytes)
                throw new ArgumentException("握手请求超过长度上限。");
            return body;
        }

        /// <summary>
        /// 从握手正文解出请求并校验：会话类型合法，恢复凭据若存在必须是 32 字节。
        /// </summary>
        /// <param name="body">SessionOpen 帧的正文。</param>
        internal static SessionOpenRequest Decode(byte[] body)
        {
            var request = MemoryPackSerializer.Deserialize<SessionOpenRequest>(body);
            ValidateKind(request?.SessionKind);
            if (request.ReconnectKey != null && request.ReconnectKey.Length != KeyBytes)
                throw new ArgumentException("恢复凭据长度无效。");
            return request;
        }
    }
}
