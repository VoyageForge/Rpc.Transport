using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using NUnit.Framework;
using VoyageForge.Rpc.Samples;
using VoyageForge.Rpc.Samples.Contracts;

namespace VoyageForge.Rpc.Transport.Tests.Samples
{
    public sealed class DirectAttachTests
    {
        [Test]
        public void 接管已有连接后可登录并读取对端会话()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var socket = new TcpClient();
                socket.Connect((IPEndPoint)listener.LocalEndpoint);
                using var remote = SessionSample.CreateSession(listener.AcceptTcpClient());
                using var local = SessionSample.CreateSession(socket);
                var login = SessionSample.LoginAsync(local, "demo", "sample", timeout.Token);
                Assert.AreEqual("Connected: demo", login.GetAwaiter().GetResult());
                var identity = local.Remote<ISessionApi>().WhoAmIAsync();
                Assert.IsTrue(identity.Wait(5000));
                Assert.AreEqual("demo", identity.Result);
                Assert.AreEqual("demo", remote.Blackboard["User"]);
            }
            finally { listener.Stop(); }
        }
    }
}
