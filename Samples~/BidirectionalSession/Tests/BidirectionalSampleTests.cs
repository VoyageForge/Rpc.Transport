using VoyageForge.Rpc.Transport.Tcp;
using System;
using System.Net;
using System.Threading;
using NUnit.Framework;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;

namespace VoyageForge.Rpc.Transport.Tests.Samples
{
    /// <summary>通过示例的公开入口运行真实 TCP 调用，覆盖双向通知与登录失败路径。</summary>
    public sealed class BidirectionalSampleTests
    {
        [Test]
        public void 缺少必需的介绍时释放候选会话()
        {
            using var server = new TcpServer();
            ServerSession candidate = null;
            server.RegisterSession("sample", () => candidate = new ServerSession());
            using var client = new TcpRpcClient<ClientSession>("sample");
            Exception failure = null;
            client.Start(server.Start(new IPEndPoint(IPAddress.Loopback, 0)), failed: e => failure = e);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (failure == null)
            {
                Assert.Less(watch.ElapsedMilliseconds, 5000);
                server.Poll();
                client.Poll();
                Thread.Sleep(1);
            }
            StringAssert.Contains("ResumeRejected", failure.Message);
            Assert.IsTrue(candidate.Closed.IsCompleted);
            Assert.IsEmpty(server.Sessions);
            Assert.IsNull(client.CurrentSession);
        }

        /// <summary>一次真实握手交付两端的不同 DTO；恢复路径核对 Hello 并保留原实例。</summary>
        [Test]
        public void 首次握手交付设备信息且恢复沿用原会话()
        {
            using var server = new TcpServer();
            server.RegisterSession<ServerSession, ServerHello>("sample", new ServerHello { Name = "中控" });
            using var client = new TcpRpcClient<ClientSession>("sample");
            var address = server.Start(new IPEndPoint(IPAddress.Loopback, 0));
            ServerSession original = null;
            int resumed = 0;
            server.Connected += session =>
            {
                original = (ServerSession)session;
                Assert.AreEqual("device-a", original.DeviceId);
            };
            server.Resumed += session => { Assert.AreSame(original, session); resumed++; };
            client.Resumed += _ => resumed++;
            bool clientStopped = false;
            void Wait(Func<bool> done)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (!done())
                {
                    Assert.Less(watch.ElapsedMilliseconds, 5000);
                    server.Poll();
                    if (!clientStopped) client.Poll();
                    Thread.Sleep(1);
                }
            }

            client.Start(address, new ClientHello { DeviceId = "device-a" });
            Wait(() => original != null && client.CurrentSession != null);
            var local = client.CurrentSession;
            Assert.AreEqual("中控", local.Name);
            local.AutoReconnect = true;
            local.Suspend();
            Wait(() => resumed == 2);
            Assert.AreSame(local, client.CurrentSession);

            string key = local.ReconnectKey;
            local.Suspend();
            client.Dispose();
            clientStopped = true;
            Wait(() => original.IsSuspended);
            using var candidate = new TcpRpcClient<ClientSession>("sample");
            Exception rejected = null;
            candidate.Start(address, new ClientHello { DeviceId = "device-b" }, key: key, failed: e => rejected = e);
            Wait(() => { candidate.Poll(); return rejected != null; });
            StringAssert.Contains("ResumeRejected", rejected.Message);
            Assert.IsTrue(original.IsSuspended);
            Assert.AreEqual("device-a", original.DeviceId);
        }

        [Test]
        public void 构造Session可注入本实例的Controller工厂()
        {
            var controller = new AccountController();
            using var custom = new ServerSession(createAccountController: () => controller);
            using var standard = new ServerSession();
            Assert.AreSame(controller, custom.Local<AccountController>());
            Assert.AreNotSame(controller, standard.Local<AccountController>());
            Assert.IsNull(custom.Connection);
        }

        [Test]
        public void 完整示例返回欢迎消息及服务端用户()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var results = BidirectionalSessionSample.RunAsync(timeout.Token).GetAwaiter().GetResult();
            CollectionAssert.AreEqual(new[] { "欢迎 demo", "当前用户：demo" }, results);
        }

        [Test]
        public void 登录失败双方黑板保持为空且同一连接可重新登录()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var listener = SampleServer.Listen();
            try
            {
                using var client = SampleClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint).GetAwaiter().GetResult();
                using var server = SampleServer.AcceptAsync(listener).GetAwaiter().GetResult();
                var api = client.Remote<IAccountApi>();
                var error = Assert.Throws<RpcSessionException>(() =>
                    api.LoginAsync("demo", "invalid", timeout.Token).GetAwaiter().GetResult());
                StringAssert.Contains("账号或密码错误", error.Message);
                Assert.IsTrue(server.Blackboard.IsEmpty);
                Assert.IsTrue(client.Blackboard.IsEmpty);

                api.LoginAsync("demo", "sample", timeout.Token).GetAwaiter().GetResult();
                Assert.AreEqual("欢迎 demo", client.Local<NotificationController>().ReadWelcome());
                Assert.AreEqual("demo", api.GetProfileAsync(timeout.Token).GetAwaiter().GetResult());
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
