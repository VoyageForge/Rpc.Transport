using VoyageForge.Rpc.Transport.Tcp;
using System;
using System.Collections;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using VoyageForge.Rpc.Transport.Unity;

namespace VoyageForge.Rpc.Transport.Tests
{
    public sealed class RpcUnityLinkerTests
    {
        [Test]
        public void Player缺少派发器时拒绝手动轮询和后台调度()
        {
            var events = new RpcEventQueue();
            var error = Assert.Throws<InvalidOperationException>(events.EnsureUnityDispatcher);
            StringAssert.Contains("RpcUnityDispatcher", error.Message);
            StringAssert.Contains("VoyageForge.Rpc.Transport.Unity.dll", error.Message);

            // 后台调度能交付事件，但无法执行要求 Unity 主线程的 RPC。
            events.UseAutomaticDispatch();
            Assert.Throws<InvalidOperationException>(events.EnsureUnityDispatcher);
        }

        [Test]
        public void 仅引用通讯核心的Player仍会扫描Unity程序集的启动入口()
        {
            var dispatcher = typeof(RpcUnityDispatcher);
            Assert.IsTrue(dispatcher.Assembly.IsDefined(typeof(UnityEngine.Scripting.AlwaysLinkAssemblyAttribute), false),
                "没有场景引用时，UnityLinker 需要扫描派发器所在的程序集。");
            var methods = dispatcher.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsTrue(methods.Any(method =>
                method.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>()?.loadType ==
                RuntimeInitializeLoadType.SubsystemRegistration),
                "Unity 必须在场景加载前注册 RPC 宿主。");
        }
    }

    public sealed class RpcTcpUnityLifetimeTests
    {
        private const string PortKey = "VoyageForge.Rpc.Tests.ExitPlayModePort";

        private sealed class Peer : Session
        {
            public Peer() : base(null) { }
            public Peer(TcpClient socket) : this() => Attach(socket);
        }

        /// <summary>进入真实播放模式后再创建网络组件。</summary>
        [UnitySetUp]
        public IEnumerator EnterPlay()
        {
            yield return new EnterPlayMode();
            // 当前打开的示例场景可能已有业务管理器。仅在播放实例中移除，隔离测试宿主。
            foreach (var existing in UnityEngine.Object.FindObjectsOfType<TcpRpcServerHost>())
                UnityEngine.Object.Destroy(existing.gameObject);
            yield return null;
        }

        [UnityTest]
        public IEnumerator 生成的服务端和客户端只需端口即可调用主线程方法()
        {
            Assert.IsNull(UnityEngine.Object.FindObjectOfType<TcpRpcServerHost>());
            int main = Thread.CurrentThread.ManagedThreadId;
            IPEndPoint address;
            using (var server = ThreadProbeServer.Start(0))
            {
                address = server.LocalEndpoint;
                Assert.AreEqual(IPAddress.Loopback, address.Address);
                using var timeout = new CancellationTokenSource(5000);
                var connect = ThreadProbeClient.ConnectAsync(address.Port, timeout.Token);
                while (!connect.IsCompleted && !timeout.IsCancellationRequested) yield return null;
                Assert.IsTrue(connect.IsCompleted);
                using var client = connect.GetAwaiter().GetResult();
                Assert.AreEqual(RpcSessionState.Connected, client.State);
                Assert.AreSame(client, client.Remote<IThreadProbeApi>());
                var echo = client.EchoAsync("main=");
                while (!echo.IsCompleted && !timeout.IsCancellationRequested) yield return null;
                Assert.IsTrue(echo.IsCompleted);
                Assert.AreEqual("main=" + main, echo.GetAwaiter().GetResult());
            }
            AssertReusable(address);
        }

        /// <summary>客户端场景无需服务端组件，也无需轮询客户端。派发器关闭时释放客户端。</summary>
        [UnityTest]
        public IEnumerator 独立客户端无需场景服务端宿主()
        {
            Assert.IsNull(UnityEngine.Object.FindObjectOfType<TcpRpcServerHost>());
            using var listener = new TcpServer();
            listener.RegisterSession<Peer>("game");
            using var client = new TcpRpcClient<Peer>("game", () => new Peer());
            client.Start(listener.Start(new IPEndPoint(IPAddress.Loopback, 0)));
            float deadline = Time.realtimeSinceStartup + 5;
            while (client.CurrentSession == null && Time.realtimeSinceStartup < deadline)
            {
                listener.Poll(); // 独立的测试监听器；客户端事件由 Unity 自动交付。
                yield return null;
            }
            var session = client.CurrentSession;
            Assert.NotNull(session);
            RpcUnityDispatcher.Instance.gameObject.SetActive(false);
            Assert.IsTrue(session.Closed.IsCompleted);
            Assert.Throws<ObjectDisposedException>(client.Poll);
        }

        [UnityTest]
        public IEnumerator 只轮询服务端时客户端仍在主线程交付连接和反向调用()
        {
            int main = Thread.CurrentThread.ManagedThreadId;
            int connectedThread = 0;
            Exception failure = null;
            Task<string> reply = null;
            // 对调现有测试契约的方向，让拨号端接收服务端发起的主线程请求。
            using var server = new TcpServer();
            server.RegisterSession<RoutingClientSession>("device");
            server.Connected += session => reply = session.Remote<IThreadProbeApi>().EchoAsync("device-");
            server.Error += error => failure = error;
            using var client = new TcpRpcClient<RoutingServerSession>("device");
            Assert.DoesNotThrow(client.Events.EnsureUnityDispatcher);
            client.Connected += _ => connectedThread = Thread.CurrentThread.ManagedThreadId;
            client.Error += error => failure = error;
            client.Start(server.Start(new IPEndPoint(IPAddress.Loopback, 0)));

            float deadline = Time.realtimeSinceStartup + 5;
            while (failure == null && (connectedThread == 0 || reply?.IsCompleted != true)
                   && Time.realtimeSinceStartup < deadline)
            {
                server.Poll();
                yield return null;
            }

            Assert.IsNull(failure);
            Assert.AreEqual(main, connectedThread, "客户端没有在主线程收到 Connected。");
            Assert.IsTrue(reply?.IsCompleted == true, "客户端未应答服务端的反向调用。");
            Assert.AreEqual("device-" + main, reply.GetAwaiter().GetResult());
        }

        /// <summary>通过回环 TCP 检查两级线程标记，并验证仅返回类型不一致时拒绝调用。</summary>
        [UnityTest]
        public IEnumerator 主线程路由与返回类型参与方法编号()
        {
            int main = Thread.CurrentThread.ManagedThreadId;
            var manager = new GameObject("RPC 路由测试").AddComponent<TransportTestManager>();
            using var server = manager.CreateServer();
            using var client = new TcpRpcClient<RoutingClientSession>("routing");
            var address = server.Start(new IPEndPoint(IPAddress.Loopback, 0));
            client.Start(address);
            float deadline = Time.realtimeSinceStartup + 5;
            while (client.CurrentSession == null && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.NotNull(client.CurrentSession);

            var session = client.CurrentSession;
            var api = session.Remote<IThreadProbeApi>();
            var settings = new SerializedObject(RpcUnityDispatcher.Instance);
            settings.FindProperty("maxDispatchPerFrame").intValue = 1;
            settings.ApplyModifiedPropertiesWithoutUndo();

            ulong frameMethod = MethodIdHasher.Compute("AllForeground", "FrameAsync", Array.Empty<string>(), "global::System.Threading.Tasks.Task<int>");
            var firstFrame = session.InvokeAsync<int>(frameMethod, Array.Empty<byte>());
            var secondFrame = session.InvokeAsync<int>(frameMethod, Array.Empty<byte>());
            var foreground = api.EchoAsync("thread=");
            var background = api.ThreadAsync();
            // 用运行时哈希查找生成的 Controller 路由，同时校验两套计算规则。
            ulong method = MethodIdHasher.Compute("AllForeground", "ThreadAsync", Array.Empty<string>(), "global::System.Threading.Tasks.Task<int>");
            var controller = session.InvokeAsync<int>(method, Array.Empty<byte>());
            var otherInterface = session.Remote<IThreadInfoApi>().ThreadAsync();
            var mismatch = session.Remote<IMismatchedProbeApi>().WrongResultAsync("should not run");
            deadline = Time.realtimeSinceStartup + 5;
            var calls = new Task[] { foreground, background, controller, otherInterface, mismatch, firstFrame, secondFrame };
            while (Array.Exists(calls, call => !call.IsCompleted) && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(Array.TrueForAll(calls, call => call.IsCompleted), "RPC 调用超时");
            Assert.AreNotEqual(firstFrame.GetAwaiter().GetResult(), secondFrame.GetAwaiter().GetResult(),
                "每帧预算为 1 时，两次主线程调用必须分帧启动");
            Assert.AreEqual("thread=" + main, foreground.GetAwaiter().GetResult());
            Assert.AreNotEqual(main, background.GetAwaiter().GetResult());
            Assert.AreEqual(main, controller.GetAwaiter().GetResult());
            Assert.AreEqual(-1, otherInterface.GetAwaiter().GetResult());
            var error = Assert.Throws<RpcSessionException>(() => mismatch.GetAwaiter().GetResult());
            StringAssert.StartsWith("METHOD_NOT_FOUND", error.ErrorCode);
        }

        /// <summary>组件禁用后对端应读到 EOF，重新启用和销毁后同一端口可再次绑定。</summary>
        [UnityTest]
        public IEnumerator DisableClosesPeerAndReenableCreatesFreshEndpoint()
        {
            var go = new GameObject("TCP lifetime test");
            var lifetime = go.AddComponent<TransportTestManager>();
            var host = lifetime.CreateServer();

            var address = host.Start(new IPEndPoint(IPAddress.Loopback, 0));
            Session accepted = null;
            host.Connected += session => accepted = session;
            using var remote = new TcpClient();
            remote.Connect(address);
            var frames = new Tcp.TcpFrameProtocol(1024);
            var stream = remote.GetStream();
            frames.WriteFrameAsync(stream, CmdOp.SessionOpen, new SessionOpenRequest { SessionKind = "game" }.Encode(), default).GetAwaiter().GetResult();
            var reply = frames.ReadFrameAsync(stream, default);
            float deadline = Time.realtimeSinceStartup + 5;
            while (accepted == null && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.NotNull(accepted);
            Assert.AreEqual(CmdOp.SessionReady, reply.GetAwaiter().GetResult().Value.Op);
            go.SetActive(false);
            remote.ReceiveTimeout = 2000;
            var closing = frames.ReadFrameAsync(stream, default).GetAwaiter().GetResult();
            Assert.AreEqual(CmdOp.SessionClose, closing.Value.Op);
            Assert.AreEqual(-1, remote.GetStream().ReadByte(), "Peer must observe EOF after disable");
            Assert.IsTrue(accepted.Closed.IsCompleted);
            go.SetActive(true);
            var next = lifetime.CreateServer();

            Assert.AreEqual(address, next.Start(address));
            UnityEngine.Object.Destroy(go);
            yield return null;
            AssertReusable(address);
        }

        /// <summary>两端已挂起、客户端准备重连时禁用组件，应永久释放会话并取消在途握手。</summary>
        [UnityTest]
        public IEnumerator 禁用时释放等待恢复的会话()
        {
            var go = new GameObject("可恢复会话生命周期测试");
            var lifetime = go.AddComponent<TransportTestManager>();
            var server = lifetime.CreateServer();

            var client = new TcpRpcClient<Peer>("game", () => new Peer());
            Session inbound = null, outbound = null;
            int resumed = 0;
            server.Connected += peer => inbound = peer;
            client.Resumed += _ => resumed++;
            var address = server.Start(new IPEndPoint(IPAddress.Loopback, 0));
            client.Start(address, peer => outbound = peer);
            float deadline = Time.realtimeSinceStartup + 5;
            while ((inbound == null || outbound == null) && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.NotNull(inbound);
            Assert.NotNull(outbound);
            outbound.Suspend();
            go.SetActive(false);
            Assert.AreEqual("CONNECTION_CLOSED", inbound.Closed.Result);
            Assert.IsFalse(outbound.Closed.IsCompleted, "独立客户端由派发器托管");
            client.Dispose();
            Assert.AreEqual("CONNECTION_CLOSED", outbound.Closed.Result);
            yield return null;
            Assert.AreEqual(0, resumed);
            AssertReusable(address);
            UnityEngine.Object.Destroy(go);
        }

        [UnityTest]
        public IEnumerator 单例释放不会关闭独立服务端()
        {
            using var independent = new Tcp.TcpServer();
            var address = independent.Start(new IPEndPoint(IPAddress.Loopback, 0));
            var mono = new GameObject("RPC manager").AddComponent<TransportTestManager>();
            var managed = mono.CreateServer();
            var managedAddress = managed.Start(new IPEndPoint(IPAddress.Loopback, 0));
            managed.Stop();
            managed.Start(managedAddress);
            UnityEngine.Object.Destroy(mono.gameObject);
            yield return null;
            AssertReusable(managedAddress);
            Assert.Throws<ObjectDisposedException>(managed.Poll);
            using var socket = new TcpClient();
            socket.Connect(address);
            independent.Poll();
            independent.Dispose();
            AssertReusable(address);
        }

        /// <summary>将监听端口保存在编辑器状态中，跨域重载验证资源清理。</summary>
        [UnityTest]
        public IEnumerator ExitPlayModeReleasesLiveListener()
        {
            var manager = new GameObject("RPC manager").AddComponent<TransportTestManager>();
            var host = TcpRpcServerHost.Instance.CreateServer();

            var address = host.Start(new IPEndPoint(IPAddress.Loopback, 0));
            SessionState.SetInt(PortKey, address.Port);
            var client = new TcpRpcClient<Peer>("game", () => new Peer());
            client.Start(address);
            float deadline = Time.realtimeSinceStartup + 5;
            while ((client.CurrentSession == null || host.Sessions.Count == 0) && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.NotNull(client.CurrentSession, "管理器应通过队列交付会话");
            var original = host.Sessions[0];
            client.CurrentSession.AutoReconnect = true;
            client.CurrentSession.Suspend();
            deadline = Time.realtimeSinceStartup + 5;
            while (!client.CurrentSession.IsConnected && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.IsTrue(client.CurrentSession.IsConnected);
            Assert.AreSame(original, host.Sessions[0]);
            Assert.AreEqual(1, manager.Created);
            // 刻意遗漏 Stop 和 Dispose，LeavePlay 会在退出后验证端口可立即重绑。
        }

        /// <summary>退出播放后实际重绑监听端口，检查退出路径。</summary>
        [UnityTearDown]
        public IEnumerator LeavePlay()
        {
            yield return new ExitPlayMode();
            int port = SessionState.GetInt(PortKey, 0);
            SessionState.EraseInt(PortKey);
            if (port != 0) AssertReusable(new IPEndPoint(IPAddress.Loopback, port));
        }

        private static void AssertReusable(IPEndPoint address)
        {
            var listener = new TcpListener(address);
            try { listener.Start(); } finally { listener.Stop(); }
        }
    }
}
