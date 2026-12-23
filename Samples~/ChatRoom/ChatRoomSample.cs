using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Samples.ChatRoom
{
    /// <summary>在 Unity 主线程运行。每个客户端独占会话，服务端的房间目录由所有会话共享。</summary>
    public static class ChatRoomSample
    {
        public static async Task<string> RunAsync()
        {
            using var server = Start(0);
            int port = server.LocalEndpoint.Port;
            using var alice = await ConnectAsync(port, "小雨");
            using var bob = await ConnectAsync(port, "小林");

            var room = await alice.Rooms.CreateAsync("周末出游");
            await alice.Rooms.JoinAsync(room.Id);
            await bob.Rooms.JoinAsync(room.Id);

            string received = null;
            bob.MessageReceived += (id, sender, text) => received = sender + "说「" + text + "」";
            // 服务端等待同房间所有客户端的收件回调完成，再返回发送结果。
            await alice.Rooms.SendAsync("周六见");
            return received ?? throw new InvalidOperationException("第二个客户端没有收到消息。");
        }

        public static TcpServer Start(int port)
        {
            var server = new TcpServer();
            try
            {
                var directory = new RoomDirectory(server.Sessions);
                server.RegisterSession(ChatClientSession.Kind, () => new ChatServerSession { Directory = directory });
                server.Start(port);
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }

        public static async Task<ChatClientSession> ConnectAsync(int port, string nickname,
            CancellationToken ct = default)
        {
            var client = new ChatClientSession();
            try
            {
                var address = new IPEndPoint(IPAddress.Loopback, port);
                await client.ConnectAsync(address, new ChatHello { DisplayName = nickname }, ct);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
