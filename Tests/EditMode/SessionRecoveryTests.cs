using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Tests
{
    /// <summary>用真实回环 TCP 和两个独立端点验证恢复，全程不注册登录接口。</summary>
    public sealed class SessionRecoveryTests
    {
        private sealed class Peer : Session
        {
            public override string SessionKind => "game";

            public Peer(RpcControllerRegistry routes = null) : base(routes)
            {
                RegisterRemote<Func<Task<int>>>(() => InvokeAsync<int>(7, Array.Empty<byte>()));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void 主动连接的原实例手动恢复且两端均可确认关闭(bool serverCloses)
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            var address = server.Start(Loopback);
            using var local = new Peer();
            var connect = local.ConnectAsync(address);
            Until(() => connect.IsCompleted && server.Sessions.Count == 1, server.Poll);
            connect.GetAwaiter().GetResult();
            var remote = server.Sessions[0];
            var suspended = new TaskCompletionSource<bool>();
            var resumed = new TaskCompletionSource<bool>();
            local.Suspended += () => suspended.TrySetResult(true);
            local.Resumed += () => resumed.TrySetResult(true);
            local.Blackboard["name"] = "demo";
            Assert.IsFalse(local.AutoReconnect);
            local.Suspend();
            Until(() => remote.IsSuspended && suspended.Task.IsCompleted, server.Poll);
            Assert.IsTrue(local.IsSuspended);
            var resume = local.ReconnectAsync();
            Until(() => resume.IsCompleted && remote.IsConnected, server.Poll);
            resume.GetAwaiter().GetResult();
            Assert.AreSame(remote, server.Sessions[0]);
            Assert.IsTrue(resumed.Task.IsCompleted);
            Assert.AreEqual("demo", local.Blackboard["name"]);
            local.AutoReconnect = true;
            var close = (serverCloses ? remote : local).CloseAsync();
            Until(() => close.IsCompleted && local.Closed.IsCompleted && server.Sessions.Count == 0, server.Poll);
            Assert.IsTrue(close.GetAwaiter().GetResult());
            Assert.IsTrue(remote.Closed.IsCompleted);
            Assert.IsFalse(local.IsSuspended);
            Assert.IsNull(local.ReconnectKey);
        }

        [Test]
        public void 关闭确认超时仍释放挂起写入且重复关闭共用一次握手()
        {
            using var local = new Peer();
            using var silent = new HandshakeConnection();
            local.Attach(silent);
            var close = local.CloseAsync();
            Assert.AreEqual(RpcSessionState.Closing, local.State);
            Assert.IsNull(local.Connection);
            Assert.AreSame(close, local.CloseAsync());
            Assert.AreEqual((byte)CmdOp.SessionClose, silent.Reply[0]);
            Assert.IsTrue(close.Wait(4000));
            Assert.IsFalse(close.Result);
            Assert.IsTrue(silent.IsClosed);
            Assert.IsTrue(local.Closed.IsCompleted);
        }

        [Test]
        public void 已撤销的拨号不能取消或接管新的拨号()
        {
            using var local = new Peer();
            using var wire = new HandshakeConnection();
            var first = new object();
            var second = new object();
            Assert.IsTrue(local.Lifetime.TryBeginConnect(first));
            Assert.IsFalse(local.Lifetime.TryBeginConnect(second));
            local.Lifetime.CancelConnect(first);
            Assert.IsTrue(local.Lifetime.TryBeginConnect(second));
            local.Lifetime.CancelConnect(first);
            Assert.AreEqual(RpcSessionState.Connecting, local.State);
            Assert.Throws<InvalidOperationException>(() => local.Lifetime.Attach(wire, 30000, false, first));
            Assert.IsNull(local.Connection);
            local.Lifetime.CancelConnect(second);
            Assert.AreEqual(RpcSessionState.Created, local.State);
        }

        [Test]
        public void 首次握手失败后同一实例可以再次拨号()
        {
            using var server = new TcpServer();
            var address = server.Start(Loopback);
            using var local = new Peer();
            Assert.AreEqual(RpcSessionState.Created, local.State);
            var failed = local.ConnectAsync(address);
            Assert.AreEqual(RpcSessionState.Connecting, local.State);
            Until(() => failed.IsCompleted, server.Poll);
            Assert.IsInstanceOf<IOException>(failed.Exception.GetBaseException());
            Assert.IsFalse(local.Closed.IsCompleted);
            Assert.AreEqual(RpcSessionState.Created, local.State);
            server.RegisterSession("game", () => new Peer());
            var connected = local.ConnectAsync(address);
            Until(() => connected.IsCompleted && server.Sessions.Count == 1, server.Poll);
            connected.GetAwaiter().GetResult();
            Assert.IsTrue(local.IsConnected);
        }

        private sealed class LifecyclePeer : Session
        {
            internal readonly List<string> Calls = new List<string>();
            internal LifecyclePeer() : base(null)
            {
                Connected += () => Calls.Add("connected");
                Suspended += () => Calls.Add("suspended");
                Reconnecting += () => Calls.Add("reconnecting");
                ReconnectFailed += _ => Calls.Add("failed");
                Resumed += () => Calls.Add("resumed");
                Terminated += reason => Calls.Add(reason);
            }

            protected override void OnConnected() => Calls.Add("OnConnected");
            protected override void OnSuspended() => Calls.Add(LastSuspensionReason);
            protected override void OnReconnecting() => Calls.Add("OnReconnecting");
            protected override void OnReconnectFailed(Exception error) => Calls.Add("OnReconnectFailed");
            protected override void OnResumed() => Calls.Add("OnResumed");
            protected override void OnClosed(string reason) => Calls.Add("OnClosed");
        }

        [Test]
        public void 直接接管连接同样通知就绪且重复释放只通知一次()
        {
            using var local = new LifecyclePeer();
            using var wire = new HandshakeConnection();
            wire.Written.SetResult(true);
            local.Attach(wire);
            local.Dispose();
            local.Dispose();
            CollectionAssert.AreEqual(new[] { "OnConnected", "connected", "OnClosed", "CONNECTION_CLOSED" }, local.Calls);
        }

        [Test]
        public void 就绪事件中停止端点会先完成就绪通知再交付终态()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var local = new LifecyclePeer();
            using var client = new TcpRpcClient<LifecyclePeer>("game", () => local);
            local.Connected += client.Stop;
            local.Connected += () => local.Calls.Add("lastConnectedListener");
            client.Start(server.Start(Loopback));
            Until(() => local.Closed.IsCompleted, () => { server.Poll(); client.Poll(); });
            CollectionAssert.AreEqual(new[] { "OnConnected", "connected", "lastConnectedListener",
                "OnClosed", "CONNECTION_CLOSED" }, local.Calls);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void 手动和自动恢复按顺序交付钩子与事件且停止只通知一次(bool automatic)
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var local = new LifecyclePeer { AutoReconnect = automatic };
            using var client = new TcpRpcClient<LifecyclePeer>("game", () => local);
            void Poll() { server.Poll(); client.Poll(); }
            client.Start(server.Start(Loopback));
            Until(() => client.CurrentSession != null && server.Sessions.Count == 1, Poll);
            local.Suspend();
            Until(() => server.Sessions[0].IsSuspended, server.Poll);
            var resume = automatic ? Task.CompletedTask : local.ReconnectAsync();
            Until(() => resume.IsCompleted && local.IsConnected && local.Calls.Contains("resumed"), Poll);
            resume.GetAwaiter().GetResult();
            client.Stop();
            client.Stop();
            CollectionAssert.AreEqual(new[] { "OnConnected", "connected", "CONNECTION_LOST", "suspended",
                "OnReconnecting", "reconnecting", "OnResumed", "resumed", "OnClosed", "CONNECTION_CLOSED" }, local.Calls);
        }

        [Test]
        public void 挂起后开启自动恢复只替换通道且状态与回调一致()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var local = new Peer();
            using var client = new TcpRpcClient<Peer>("game", () => local);
            var states = new List<RpcSessionState>();
            void Record() => states.Add(local.State);
            local.Connected += Record;
            local.Suspended += Record;
            local.Reconnecting += Record;
            local.Resumed += Record;
            local.Terminated += _ => Record();
            void Poll() { server.Poll(); client.Poll(); }

            client.Start(server.Start(Loopback));
            Until(() => local.IsConnected && server.Sessions.Count == 1, Poll);
            var first = local.Lifetime.Channel;
            var proxy = local.Remote<Func<Task<int>>>();
            local.Suspend();
            Until(() => server.Sessions[0].IsSuspended && states.Count == 2, Poll);
            Assert.IsNull(local.Connection);
            local.AutoReconnect = true;
            Until(() => local.IsConnected && states.Count >= 4, Poll);

            Assert.AreNotSame(first, local.Lifetime.Channel);
            Assert.AreSame(proxy, local.Remote<Func<Task<int>>>());
            local.Lifetime.ReceiveCloseAsync(first).GetAwaiter().GetResult();
            Assert.IsTrue(local.IsConnected);
            client.Stop();
            CollectionAssert.AreEqual(new[]
            {
                RpcSessionState.Connected, RpcSessionState.Suspended, RpcSessionState.Reconnecting,
                RpcSessionState.Connected, RpcSessionState.Closed
            }, states);
        }

        [Test]
        public void 恢复凭据被拒先通知本次失败再交付终态()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var local = new LifecyclePeer();
            using var client = new TcpRpcClient<LifecyclePeer>("game", () => local);
            void Poll() { server.Poll(); client.Poll(); }
            client.Start(server.Start(Loopback));
            Until(() => client.CurrentSession != null && server.Sessions.Count == 1, Poll);
            local.Suspend();
            Until(() => server.Sessions[0].IsSuspended, server.Poll);
            server.Sessions[0].Dispose();
            var resume = local.ReconnectAsync();
            Until(() => resume.IsCompleted && local.Calls.Contains("RESUME_REJECTED"), Poll);
            Assert.IsTrue(resume.IsFaulted);
            CollectionAssert.AreEqual(new[] { "OnConnected", "connected", "CONNECTION_LOST", "suspended",
                "OnReconnecting", "reconnecting", "OnReconnectFailed", "failed", "OnClosed", "RESUME_REJECTED" }, local.Calls);
        }

        private static byte[] OpenBody(byte[] ticket = null, string kind = "game") =>
            new SessionOpenRequest { SessionKind = kind, ReconnectKey = ticket }.Encode();

        private static readonly IPEndPoint Loopback = new IPEndPoint(IPAddress.Loopback, 0);

        private static void Until(Func<bool> done, Action poll)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                Assert.Less(watch.ElapsedMilliseconds, 6000, "等待网络状态超时");
                poll();
                Thread.Sleep(1);
            }
        }

        [Test]
        public void 服务端握手超时关闭未交付的连接()
        {
            using var server = new HandshakeServer();
            Assert.AreEqual(15000, server.HandshakeTimeoutMilliseconds);
            Assert.Throws<ArgumentOutOfRangeException>(() => server.HandshakeTimeoutMilliseconds = 0);
            server.HandshakeTimeoutMilliseconds = 100;
            using var silent = new HandshakeConnection();
            server.Accept(silent);
            server.HandshakeTimeoutMilliseconds = 60000;
            Until(() => silent.IsClosed, server.Poll);
            Assert.IsEmpty(server.Sessions);
        }

        [Test]
        public void 客户端等不到握手应答按端点配置超时()
        {
            var listener = new TcpListener(Loopback);
            listener.Start();
            try
            {
                using var client = new TcpRpcClient<Peer>("game", () => new Peer())
                {
                    HandshakeTimeoutMilliseconds = 200
                };
                Exception failed = null;
                client.Start((IPEndPoint)listener.LocalEndpoint, failed: error => failed = error);
                Until(() => failed != null, client.Poll);
                Assert.IsInstanceOf<TimeoutException>(failed);
                Assert.IsNull(client.CurrentSession);
            }
            finally { listener.Stop(); }
        }

        [Test]
        public void 连续写入握手和下一包时先确认再交付()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var socket = new TcpClient();
            socket.Connect(server.Start(Loopback));
            var wire = socket.GetStream();
            var protocol = new TcpFrameProtocol(1024);
            using var batch = new MemoryStream();
            protocol.WriteFrameAsync(batch, CmdOp.SessionOpen, OpenBody(), CancellationToken.None).GetAwaiter()
                .GetResult();
            protocol.WriteFrameAsync(batch, CmdOp.Ping, null, CancellationToken.None).GetAwaiter().GetResult();
            byte[] bytes = batch.ToArray();
            wire.Write(bytes, 0, bytes.Length);

            foreach (var expected in new[] { CmdOp.SessionReady, CmdOp.Pong })
            {
                var response = protocol.ReadFrameAsync(wire, CancellationToken.None);
                Until(() => response.IsCompleted, server.Poll);
                Assert.AreEqual(expected, response.Result.Value.Op);
            }
        }

        [Test]
        public void 建立会话前可先Ping再发送SessionOpen()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var socket = new TcpClient();
            socket.Connect(server.Start(Loopback));
            var wire = socket.GetStream();
            var protocol = new TcpFrameProtocol(1024);

            RpcWire.Frame Send(CmdOp op)
            {
                protocol.WriteFrameAsync(wire, op, op == CmdOp.SessionOpen ? OpenBody() : null, CancellationToken.None)
                    .GetAwaiter().GetResult();
                var read = protocol.ReadFrameAsync(wire, CancellationToken.None);
                Until(() => read.IsCompleted, server.Poll);
                return read.Result.Value;
            }

            Assert.AreEqual(CmdOp.Pong, Send(CmdOp.Ping).Op);
            var ready = Send(CmdOp.SessionOpen);
            Assert.AreEqual(CmdOp.SessionReady, ready.Op);
            Assert.AreEqual(32, ready.Payload.Length);
        }

        [Test]
        public void 通过IP端口和旧凭据在新客户端接回服务端会话()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            var address = server.Start(Loopback);
            Session original = null, resumed = null, clientSession = null;
            server.Connected += peer => original = peer;
            server.Resumed += peer => resumed = peer;
            string key;
            using (var first = new TcpRpcClient<Peer>("game", () => new Peer()))
            {
                first.Start("127.0.0.1", address.Port, completed: peer => clientSession = peer);
                Until(() => original != null && clientSession != null, () =>
                {
                    server.Poll();
                    first.Poll();
                });
                key = clientSession.ReconnectKey;
                Assert.IsNotEmpty(key);
                clientSession.Suspend();
            }

            Until(() => original.IsSuspended, server.Poll);
            using var next = new TcpRpcClient<Peer>("game", () => new Peer());
            Session newClient = null;
            next.Start("127.0.0.1", address.Port, key, peer => newClient = peer);
            Until(() => resumed != null && newClient != null, () =>
            {
                server.Poll();
                next.Poll();
            });
            Assert.AreSame(original, resumed);
            Assert.AreEqual(key, newClient.ReconnectKey);
            Assert.AreNotSame(clientSession, newClient);
        }

        [Test]
        public void 恢复同一会话和代理且旧调用不会重发()
        {
            var routes = new RpcControllerRegistry();
            int calls = 0;
            var finishOld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            routes.Register(new RpcMethodDescriptor
            {
                MethodId = 7, ControllerName = "Echo", MethodName = "Echo", Signature = "()",
                Handler = async (session, _, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 1) await finishOld.Task.ConfigureAwait(false);
                    return MemoryPack.MemoryPackSerializer.Serialize((int)session.Blackboard["value"]);
                }
            });
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer(routes));
            using var client = new TcpRpcClient<Peer>("game", () => new Peer());
            Session inbound = null, outbound = null;
            int opens = 0, resumes = 0, suspends = 0;
            server.Connected += peer =>
            {
                inbound = peer;
                opens++;
            };
            client.Connected += peer =>
            {
                outbound = peer;
                opens++;
            };
            server.Resumed += peer =>
            {
                Assert.AreSame(inbound, peer);
                resumes++;
            };
            client.Resumed += peer =>
            {
                Assert.AreSame(outbound, peer);
                resumes++;
            };
            client.Suspended += _ => suspends++;
            server.Suspended += _ => suspends++;

            void Poll()
            {
                server.Poll();
                client.Poll();
            }

            client.Start(server.Start(Loopback));
            Until(() => opens == 2, Poll);
            var oldConnection = outbound.Connection;
            Assert.IsNotNull(oldConnection);
            var proxy = outbound.Remote<Func<Task<int>>>();
            inbound.Blackboard["value"] = 42;
            var old = proxy();
            try
            {
                Until(() => Volatile.Read(ref calls) == 1, Poll);
                outbound.AutoReconnect = true;
                outbound.Suspend();
                Assert.IsTrue(outbound.IsSuspended);
                Assert.Throws<IOException>(() => proxy().GetAwaiter().GetResult());
                Assert.Throws<RpcSessionException>(() => old.GetAwaiter().GetResult());
                Until(() => resumes == 2, Poll);
                var restoredConnection = outbound.Connection;
                Assert.IsNotNull(restoredConnection);
                Assert.AreNotSame(oldConnection, restoredConnection);
                // 旧连接的迟到通知不得清掉刚刚恢复的连接。
                outbound.Lifetime.Lost(oldConnection, "CONNECTION_LOST");
                Assert.AreSame(restoredConnection, outbound.Connection);
                Assert.AreSame(proxy, outbound.Remote<Func<Task<int>>>());
                Assert.IsFalse(outbound.Closed.IsCompleted);
                finishOld.TrySetResult(true);
                var current = proxy();
                Until(() => current.IsCompleted, Poll);
                Assert.AreEqual(42, current.GetAwaiter().GetResult());
                Assert.AreEqual(2, calls);
                Assert.AreEqual(2, opens);
                Assert.AreEqual(2, suspends);
            }
            finally
            {
                finishOld.TrySetResult(true);
            }
        }

        [Test]
        public void 客户端放弃后服务端到期释放且只通知一次()
        {
            using var server = new TcpServer(180);
            server.RegisterSession("game", () => new Peer());
            using var client = new TcpRpcClient<Peer>("game", () => new Peer());
            Session accepted = null, connected = null;
            int terminated = 0;
            server.Connected += peer => accepted = peer;
            server.Disconnected += (_, reason) =>
            {
                Assert.AreEqual("RESUME_EXPIRED", reason);
                terminated++;
            };
            client.Start(server.Start(Loopback), peer => connected = peer);
            Until(() => accepted != null && connected != null, () =>
            {
                client.Poll();
                server.Poll();
            });
            accepted.Blackboard["value"] = new object();
            connected.Suspend();
            client.Dispose();
            Assert.AreEqual("CONNECTION_CLOSED", connected.Closed.Result);
            // 即使应用暂时停止轮询，保留期限也由单次定时器独立执行。
            Assert.IsTrue(accepted.Closed.Wait(3000));
            Assert.IsFalse(accepted.IsSuspended);
            Assert.IsTrue(accepted.Blackboard.IsEmpty);
            server.Poll();
            server.Poll();
            Assert.AreEqual(1, terminated);
        }

        [Test]
        public void 服务端释放在线会话时通知客户端永久结束()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            using var client = new TcpRpcClient<Peer>("game", () => new Peer());
            Session inbound = null, outbound = null;
            int opens = 0;
            server.Connected += peer =>
            {
                inbound = peer;
                opens++;
            };
            client.Start(server.Start(Loopback), peer => outbound = peer);

            void Poll()
            {
                server.Poll();
                client.Poll();
            }

            Until(() => inbound != null && outbound != null, Poll);
            inbound.Dispose();
            Until(() => outbound.Closed.IsCompleted, Poll);
            Assert.AreEqual("PEER_CLOSED", outbound.Closed.Result);
            Assert.AreEqual(1, opens);
        }

        /// <summary>Busy 应答只结束本次握手；端点可以等待退避后恢复，也可以在等待期间停止。</summary>
        [TestCase(false)]
        [TestCase(true)]
        public void 恢复繁忙后按退避重试或随端点停止(bool stopDuringDelay)
        {
            var listener = new TcpListener(Loopback);
            listener.Start();
            try
            {
                var address = (IPEndPoint)listener.LocalEndpoint;
                var frames = new TcpFrameProtocol(1024);
                using var client = new TcpRpcClient<Peer>("game", () => new Peer());

                TcpClient Reply(CmdOp op, byte[] payload)
                {
                    Until(listener.Pending, client.Poll);
                    var socket = listener.AcceptTcpClient();
                    try
                    {
                        var stream = socket.GetStream();
                        var open = frames.ReadFrameAsync(stream, default);
                        Until(() => open.IsCompleted, client.Poll);
                        Assert.AreEqual(CmdOp.SessionOpen, open.Result.Value.Op);
                        frames.WriteFrameAsync(stream, op, payload, default).GetAwaiter().GetResult();
                        return socket;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                client.Start(address);
                using var initial = Reply(CmdOp.SessionReady, new byte[32]);
                Until(() => client.CurrentSession != null, client.Poll);
                var original = client.CurrentSession;
                original.AutoReconnect = true;
                original.Suspend();
                bool busy = false;
                client.Start(address.Address.ToString(), address.Port, original.ReconnectKey, failed: _ => busy = true);
                using var refused = Reply(CmdOp.ResumeBusy, null);
                Until(() => busy, client.Poll);
                if (stopDuringDelay)
                {
                    client.Stop();
                    Thread.Sleep(350);
                    client.Poll();
                    Assert.IsFalse(listener.Pending());
                    Assert.IsTrue(original.Closed.IsCompleted);
                    return;
                }

                using var restored = Reply(CmdOp.SessionReady, null);
                Until(() => original.IsConnected, client.Poll);
                Assert.AreSame(original, client.CurrentSession);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void 凭据不能接管活跃连接且清理后不可复用()
        {
            using var server = new TcpServer();
            server.RegisterSession("game", () => new Peer());
            var address = server.Start(Loopback);
            var frames = new TcpFrameProtocol(1024);
            Session accepted = null;
            int opens = 0;
            server.Connected += peer =>
            {
                accepted = peer;
                opens++;
            };

            RpcWire.Frame Open(TcpClient socket, byte[] ticket, string kind = "game")
            {
                socket.Connect(address);
                var wire = socket.GetStream();
                frames.WriteFrameAsync(wire, CmdOp.SessionOpen, OpenBody(ticket, kind), CancellationToken.None)
                    .GetAwaiter().GetResult();
                var response = frames.ReadFrameAsync(wire, CancellationToken.None);
                Until(() => response.IsCompleted, server.Poll);
                return response.Result.Value;
            }

            using var first = new TcpClient();
            var hello = Open(first, null);
            Assert.AreEqual(CmdOp.SessionReady, hello.Op);
            Assert.AreEqual(32, hello.Payload.Length);
            Until(() => accepted != null, server.Poll);
            CollectionAssert.AreEqual(new[] { accepted }, server.Sessions);
            int lobbyCreated = 0;
            server.RegisterSession("lobby", () =>
            {
                lobbyCreated++;
                return new Peer();
            });
            using var wrongKind = new TcpClient();
            Assert.AreEqual(CmdOp.ResumeRejected, Open(wrongKind, hello.Payload, "lobby").Op);
            using var unregistered = new TcpClient();
            Assert.AreEqual(CmdOp.ResumeRejected, Open(unregistered, null, "unknown").Op);
            Assert.AreEqual(0, lobbyCreated);
            using var duplicate = new TcpClient();
            Assert.AreEqual(CmdOp.ResumeBusy, Open(duplicate, hello.Payload).Op);
            using var unknown = new TcpClient();
            Assert.AreEqual(CmdOp.ResumeRejected, Open(unknown, new byte[32]).Op);
            accepted.Dispose();
            using var abandoned = new TcpClient();
            Assert.AreEqual(CmdOp.ResumeRejected, Open(abandoned, hello.Payload).Op);
            Assert.IsEmpty(server.Sessions);
            using var lobby = new TcpClient();
            Assert.AreEqual(CmdOp.SessionReady, Open(lobby, null, "lobby").Op);
            Assert.AreEqual(1, lobbyCreated);
            Until(() => server.Sessions.Count == 1, server.Poll);
            Assert.AreEqual(2, opens);
        }

        /// <summary>由测试控制确认帧何时写完，以便稳定覆盖恢复与到期交错的情况。</summary>
        private sealed class HandshakeConnection : ConnectionBase
        {
            public byte[] Reply { get; private set; }

            public readonly TaskCompletionSource<bool>
                Written = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void StartReceiveCore()
            {
            }

            protected override void CloseTransport() => Written.TrySetCanceled();

            public override Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
            {
                Reply = packet.ToArray();
                return Written.Task;
            }

            public Task Open(byte[] ticket = null)
            {
                byte[] body = OpenBody(ticket);
                byte[] packet = new byte[body.Length + 1];
                packet[0] = (byte)CmdOp.SessionOpen;
                body.CopyTo(packet, 1);
                return DeliverPacketAsync(packet);
            }
        }

        private sealed class HandshakeServer : RpcServer
        {
            public HandshakeServer(int retentionMs = 800) : base(retentionMs)
            {
            }

            public void Accept(ConnectionBase connection) => AcceptConnection(connection);

            protected override void StopListening()
            {
            }
        }

        /// <summary>暂停第一条确认写入，让另一条连接在占位期间用同一测试凭据申请恢复。</summary>
        [TestCase(false)]
        [TestCase(true)]
        public void 同一凭据只允许首个占位且占位失败后可重新申请(bool firstWriteFails)
        {
            using var server = new HandshakeServer(30000);
            int created = 0, resumed = 0;
            server.RegisterSession("game", () =>
            {
                created++;
                return new Peer();
            });
            server.Resumed += _ => resumed++;

            using var initial = new HandshakeConnection();
            server.Accept(initial);
            var open = initial.Open();
            initial.Written.SetResult(true);
            Until(() => open.IsCompleted && server.Sessions.Count == 1, server.Poll);
            var session = server.Sessions[0];
            var ticket = initial.Reply.AsSpan(1).ToArray();
            session.Suspend();

            using var first = new HandshakeConnection();
            server.Accept(first);
            var firstOpen = first.Open(ticket);
            Until(() => first.Reply != null, server.Poll);
            Assert.AreEqual((byte)CmdOp.SessionReady, first.Reply[0]);

            using var second = new HandshakeConnection();
            server.Accept(second);
            var secondOpen = second.Open(ticket);
            Until(() => second.Reply != null, server.Poll);
            Assert.AreEqual((byte)CmdOp.ResumeBusy, second.Reply[0]);
            second.Written.SetResult(true);
            Until(() => second.IsClosed && secondOpen.IsCompleted, server.Poll);
            Assert.IsTrue(session.IsSuspended);
            Assert.AreEqual(RpcSessionState.Reconnecting, session.State);
            Assert.AreEqual(0, resumed);

            if (firstWriteFails)
                first.Written.SetException(new IOException("模拟确认写入失败"));
            else
                first.Written.SetResult(true);
            Until(() => firstOpen.IsCompleted && (firstWriteFails ? first.IsClosed : resumed == 1), server.Poll);

            Assert.AreEqual(firstWriteFails ? RpcSessionState.Suspended : RpcSessionState.Connected, session.State);

            // 被拒的连接已关闭；再发起一次独立握手，只有占位释放且原会话仍挂起时才能成功。
            using var retry = new HandshakeConnection();
            server.Accept(retry);
            var retryOpen = retry.Open(ticket);
            Until(() => retry.Reply != null, server.Poll);
            Assert.AreEqual((byte)(firstWriteFails ? CmdOp.SessionReady : CmdOp.ResumeBusy), retry.Reply[0]);
            retry.Written.SetResult(true);
            Until(() => retryOpen.IsCompleted && resumed == 1, server.Poll);
            Assert.AreSame(firstWriteFails ? retry : first, session.Connection);
            CollectionAssert.AreEqual(new[] { session }, server.Sessions);
            Assert.AreEqual(1, created);
        }

        /// <summary>两个正常 TCP 客户端并发提交同一凭据。胜者由服务端处理顺序决定。</summary>
        [Test]
        public void 两个客户端同时恢复只有一个成功且仍可在原会话调用()
        {
            using var server = new TcpServer();
            var routes = new RpcControllerRegistry();
            routes.Register(new RpcMethodDescriptor
            {
                MethodId = 7, ControllerName = "Echo", MethodName = "Read", Signature = "()",
                Handler = (session, _, ct) =>
                    Task.FromResult(MemoryPack.MemoryPackSerializer.Serialize((int)session.Blackboard["value"]))
            });
            int created = 0, resumed = 0;
            server.RegisterSession("game", () =>
            {
                created++;
                return new Peer(routes);
            });
            server.Resumed += _ => resumed++;
            var address = server.Start(Loopback);
            using var initial = new TcpRpcClient<Peer>("game", () => new Peer());
            initial.Start(address);
            Until(() => initial.CurrentSession != null && server.Sessions.Count == 1, () =>
            {
                server.Poll();
                initial.Poll();
            });
            string key = initial.CurrentSession.ReconnectKey;
            var original = server.Sessions[0];
            original.Blackboard["value"] = 42;
            initial.CurrentSession.Suspend();
            initial.Dispose();
            Until(() => original.IsSuspended, server.Poll);

            using var left = new TcpRpcClient<Peer>("game", () => new Peer());
            using var right = new TcpRpcClient<Peer>("game", () => new Peer());

            void Poll()
            {
                server.Poll();
                left.Poll();
                right.Poll();
            }

            int accepted = 0, refused = 0;

            void Start(TcpRpcClient<Peer> client) => client.Start(address.Address.ToString(), address.Port, key,
                _ => accepted++, error =>
                {
                    StringAssert.Contains(nameof(CmdOp.ResumeBusy), error.Message);
                    refused++;
                });

            Start(left);
            Start(right);
            Until(() => accepted + refused == 2 && resumed == 1, Poll);
            Assert.AreEqual(1, accepted);
            Assert.AreEqual(1, refused);
            Assert.AreNotEqual(left.CurrentSession != null, right.CurrentSession != null);
            var winner = left.CurrentSession ?? right.CurrentSession;
            var read = winner.Remote<Func<Task<int>>>()();
            Until(() => read.IsCompleted, Poll);
            Assert.AreEqual(42, read.GetAwaiter().GetResult());
            CollectionAssert.AreEqual(new[] { original }, server.Sessions);
            Assert.AreEqual(1, created);
        }

        [Test]
        public void 恢复确认待交付时原会话仍会按期结束()
        {
            using var server = new HandshakeServer();
            Session original = null;
            int resumes = 0;
            server.RegisterSession("game", () => new Peer());
            server.Connected += session => original = session;
            server.Resumed += _ => resumes++;

            using var first = new HandshakeConnection();
            server.Accept(first);
            var open = first.Open();
            first.Written.SetResult(true);
            Until(() => original != null && open.IsCompleted, server.Poll);
            Assert.AreEqual((byte)CmdOp.SessionReady, first.Reply[0]);
            original.Suspend();

            using var candidate = new HandshakeConnection();
            server.Accept(candidate);
            var resume = candidate.Open(first.Reply.AsSpan(1).ToArray());
            Until(() => candidate.Reply != null, server.Poll);
            Assert.AreEqual((byte)CmdOp.SessionReady, candidate.Reply[0]);
            Assert.IsTrue(original.IsSuspended);
            Assert.IsNull(original.Connection);
            Assert.IsTrue(original.Closed.Wait(3000), "确认帧尚未写完，候选连接不得延长原恢复期限");
            Assert.AreEqual("RESUME_EXPIRED", original.Closed.Result);

            candidate.Written.SetResult(true);
            Until(() => server.Sessions.Count == 0 && candidate.IsClosed && resume.IsCompleted, server.Poll);
            Assert.AreEqual(0, resumes);
        }

        [Test]
        public void 成功应答尚未交付时释放端点也会释放候选会话()
        {
            Session candidate = null;
            using var server = new TcpServer();
            server.RegisterSession("game", () => candidate = new Peer());
            using var socket = new TcpClient();
            socket.Connect(server.Start(Loopback));
            bool published = false;
            server.Connected += _ => published = true;
            var wire = socket.GetStream();
            new TcpFrameProtocol(1024).WriteFrameAsync(wire, CmdOp.SessionOpen, OpenBody(), CancellationToken.None)
                .GetAwaiter().GetResult();
            Until(() => candidate != null, server.Poll);
            Assert.IsFalse(published);
            server.Dispose();
            Assert.AreEqual("CONNECTION_CLOSED", candidate.Closed.Result);
            Assert.IsFalse(candidate.IsConnected);
            Assert.IsFalse(published);
        }

        [Test]
        public void 端点退出时关闭等待握手的套接字且不会创建会话()
        {
            int created = 0;
            using var server = new TcpServer();
            server.RegisterSession("game", () =>
            {
                created++;
                return new Peer();
            });
            using var socket = new TcpClient();
            socket.Connect(server.Start(Loopback));
            // 先收到 Pong，确认端点已接管物理连接且仍在等待 SessionOpen。
            var wire = socket.GetStream();
            var protocol = new TcpFrameProtocol(1024);
            protocol.WriteFrameAsync(wire, CmdOp.Ping, null, CancellationToken.None).GetAwaiter().GetResult();
            var pong = protocol.ReadFrameAsync(wire, CancellationToken.None);
            Until(() => pong.IsCompleted, server.Poll);
            Assert.AreEqual(CmdOp.Pong, pong.Result.Value.Op);

            server.Dispose();
            socket.ReceiveTimeout = 2000;
            try
            {
                Assert.AreEqual(-1, wire.ReadByte());
            }
            catch (IOException error) when (error.InnerException is SocketException socketError &&
                                            socketError.SocketErrorCode == SocketError.ConnectionReset)
            {
                // 对端退出可表现为 EOF 或 TCP reset；读取超时仍会使测试失败。
            }

            Assert.AreEqual(0, created);
        }
    }
}
