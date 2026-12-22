using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>监听 TCP 并将已接入的物理连接交给会话服务端。</summary>
    public sealed class TcpServer : RpcServer
    {
        /// <summary>当前监听器；Stop 后置空，允许再次 Start。</summary>
        private TcpListener listener;

        /// <summary>创建服务端端点并固定会话恢复窗口。</summary>
        /// <param name="retentionMilliseconds">会话断线后的保留时长，必须为正数。</param>
        public TcpServer(int retentionMilliseconds = 30000) : base(retentionMilliseconds) { }

        /// <summary>生成的服务端入口。只将指定的 Controller 暴露在本机端口。</summary>
        public static TcpServer Start(int port, string kind, Action<RpcControllerRegistry> register)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            var routes = new RpcControllerRegistry();
            register(routes);
            var server = new TcpServer();
            try
            {
                server.RegisterSession(kind, () => new ServerSession(routes));
                server.Start(port);
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }

        private sealed class ServerSession : Session
        {
            internal ServerSession(RpcControllerRegistry registry) : base(registry) { }
        }

        /// <summary>在本机自动交付事件。端口为 0 时从 LocalEndpoint 读取系统分配的端口。</summary>
        public IPEndPoint Start(int port)
        {
            Events.EnsureActive();
            if (listener != null) throw new InvalidOperationException("Already listening.");
            var address = new IPEndPoint(IPAddress.Loopback, port);
            if (Events.PostToHost == null) RpcEventQueue.AttachHost?.Invoke(this, Events);
            Events.UseAutomaticDispatch();
            return Start(address);
        }

        public IPEndPoint LocalEndpoint => (IPEndPoint)listener?.LocalEndpoint;

        /// <summary>关闭监听套接字；已接入的连接由基类统一释放。</summary>
        protected override void StopListening()
        {
            listener?.Stop();
            listener = null;
        }
        protected override void ConfigureConnection(ConnectionBase connection, int maxBytes) =>
            ((TcpConnection)connection).SetFrameProtocol(new TcpFrameProtocol(maxBytes));

        /// <summary>开始监听并返回实际绑定地址。端口传 0 时，由操作系统选择可用端口。</summary>
        public IPEndPoint Start(IPEndPoint address)
        {
            Events.EnsureActive();
            if (listener != null) throw new InvalidOperationException("Already listening.");
            var candidate = new TcpListener(address);
            try
            {
                candidate.Start();
            }
            catch
            {
                candidate.Stop();
                throw;
            }

            listener = candidate;
            var token = Events.RunToken;
            _ = Task.Run(() => AcceptLoopAsync(candidate, token));
            return (IPEndPoint)listener.LocalEndpoint;
        }

        /// <summary>在后台等待 TCP 接入。宿主接管当前 socket 后才接受下一个，限制待交付连接数。</summary>
        private async Task AcceptLoopAsync(TcpListener source, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var socket = await source.AcceptTcpClientAsync().ConfigureAwait(false);
                    var handedOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var stop = token.Register(() =>
                    {
                        socket.Dispose();
                        handedOff.TrySetCanceled();
                    });
                    Events.PostEvent(() =>
                    {
                        // socket 的所有权在宿主线程转交；Stop 也在同一线程执行。
                        stop.Dispose();
                        try { AcceptConnection(new TcpConnection(socket, SessionOpenRequest.MaxBytes)); }
                        catch (Exception error)
                        {
                            socket.Dispose();
                            ReportError(error);
                        }
                        finally { handedOff.TrySetResult(true); }
                    }, token);
                    await handedOff.Task.ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested) Events.PostEvent(() => ReportError(error), token);
            }
        }
    }
}
