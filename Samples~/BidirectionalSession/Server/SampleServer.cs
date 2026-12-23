using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server
{
    public static class SampleServer
    {
        /// <summary>注册接收登录请求的会话。传入 0 时由系统选择本机空闲端口。</summary>
        public static TcpServer Start(int port)
        {
            var server = new TcpServer();
            try
            {
                server.RegisterSession<ServerSession, ServerHello>(
                    ClientHello.Kind, new ServerHello { Name = "示例服务端" });
                server.Start(port);
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }
    }
}
