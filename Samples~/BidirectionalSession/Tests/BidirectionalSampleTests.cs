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
