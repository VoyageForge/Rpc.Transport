using System;
using System.Net;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>TCP 拨号端点。会话握手、恢复和交付顺序由公共客户端基类管理。</summary>
    public class TcpRpcClient<TSession> : Clients.RpcClient<TSession> where TSession : Session
    {
        public TcpRpcClient(string kind, Func<TSession> create = null, int retentionMilliseconds = 30000)
            : base(kind, create ?? Activator.CreateInstance<TSession>, retentionMilliseconds) { }

        protected override ConnectionBase CreateConnection(IPEndPoint address) =>
            new TcpConnection(address.AddressFamily, new TcpFrameProtocol(SessionOpenRequest.MaxBytes));

        protected override Task ConnectAsync(ConnectionBase connection, IPEndPoint address) =>
            ((TcpConnection)connection).ConnectAsync(address);

        protected override void ConfigureConnection(ConnectionBase connection, int maxFrameBytes) =>
            ((TcpConnection)connection).SetFrameProtocol(new TcpFrameProtocol(maxFrameBytes));
    }
}
