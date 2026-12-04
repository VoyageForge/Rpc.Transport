using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>一条有序消息连接。每次发送一个完整的非空包，接收方获得同样的字节。</summary>
    public abstract class ConnectionBase : IDisposable
    {
        /// <summary>当前接收方安装的顺序消费者；握手与业务阶段会被替换，旧会话不再收到包。</summary>
        private Func<ReadOnlyMemory<byte>, Task> consumer;

        /// <summary>接收循环是否已经启动；保证每条物理连接只启动一次。</summary>
        private int started;

        /// <summary>连接是否已关闭；关闭后拒绝再次启动接收或发送。</summary>
        private int closed;

        /// <summary>连接生命周期源；关闭时取消，用于让挂起的读写与心跳立即退出。</summary>
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();

        // 握手阶段仅持有完整包回调；会话确认后才创建本连接的 RPC 状态。
        private readonly object rpcGate = new object();
        private Session session;
        internal OutboundCalls Outbound { get; private set; }

        /// <summary>初始化连接并暴露生命周期令牌；此时尚未开始接收。</summary>
        protected ConnectionBase()
        {
            Lifetime = lifetime.Token;
        }

        /// <summary>按接收顺序触发，包内存可在回调返回后继续读取。</summary>
        public event Action<ReadOnlyMemory<byte>> PacketReceived;

        /// <summary>物理连接永久结束时触发一次。回调运行于传输或关闭线程。</summary>
        public event Action<string> Disconnected;

        /// <summary>连接是否已经关闭；关闭是单向的，之后不能再恢复。</summary>
        public bool IsClosed => Volatile.Read(ref closed) != 0;

        /// <summary>连接生命周期令牌；关闭时取消，读写与心跳都应以它为准。</summary>
        protected internal CancellationToken Lifetime { get; }

        /// <summary>订阅事件后启动接收。握手、恢复和业务阶段共用一次启动。</summary>
        public void StartReceiving()
        {
            if (IsClosed) throw new ObjectDisposedException(GetType().Name);
            if (Interlocked.Exchange(ref started, 1) == 0) StartReceiveCore();
        }

        /// <summary>启动派生传输的接收循环，每条物理连接只调用一次。</summary>
        protected abstract void StartReceiveCore();

        /// <summary>安装顺序消费回调。持有者可交接，底层只启动一次接收。</summary>
        internal void ReceiveWith(Func<ReadOnlyMemory<byte>, Task> handler)
        {
            Volatile.Write(ref consumer, handler);
            StartReceiving();
        }

        /// <summary>接通会话，安装业务收包回调。每条连接只能被一个会话接管一次。</summary>
        internal void StartRpc(Session owner, int idle, int timeout)
        {
            var heartbeat = new SessionHeartbeat(this);
            lock (rpcGate)
            {
                if (IsClosed) throw new IOException("连接已关闭。");
                if (session != null) throw new InvalidOperationException("连接已有会话。");
                session = owner;
                Outbound = new OutboundCalls(this);
                var inbound = new InboundCalls(owner, this);
                Volatile.Write(ref consumer, packet => DispatchRpcAsync(packet, inbound, heartbeat));
            }

            try
            {
                heartbeat.MarkFrameReceived();
                _ = Task.Run(() => heartbeat.MonitorHeartbeatAsync(idle, timeout, Lifetime));
                StartReceiving();
            }
            catch
            {
                Close("CONNECTION_LOST");
                throw;
            }
        }

        /// <summary>RPC 使用交付本包的物理连接收发响应，读循环可继续处理反向调用。</summary>
        private async Task DispatchRpcAsync(ReadOnlyMemory<byte> packet, InboundCalls inbound, SessionHeartbeat heartbeat)
        {
            if (packet.IsEmpty) throw new InvalidDataException("RPC 消息包缺少操作码。");
            var op = (CmdOp)packet.Span[0];
            var payload = packet.Slice(1);
            heartbeat.MarkFrameReceived();
            switch (op)
            {
                case CmdOp.SessionClose:
                case CmdOp.SessionClosed:
                    if (!payload.IsEmpty) throw new InvalidDataException("关闭帧正文必须为空。");
                    var owner = session;
                    if (owner != null) await owner.ReceiveCloseAsync(this, op).ConfigureAwait(false);
                    break;
                case CmdOp.Ping:
                    await SessionHeartbeat.SendHeartbeatAsync(this, CmdOp.Pong).ConfigureAwait(false);
                    break;
                case CmdOp.Pong:
                    break;
                case CmdOp.RpcResponse:
                    Outbound.HandleResponse(payload);
                    break;
                case CmdOp.RpcRequest:
                    // Controller 可以反向调用对端；读循环继续接收该调用的响应。
                    _ = inbound.HandleRequestAsync(RpcWire.ReadRequest(payload), Lifetime);
                    break;
                case CmdOp.RpcCancel:
                    inbound.HandleCancel(payload);
                    break;
                default:
                    throw new InvalidDataException("当前连接状态不能处理操作码：" + op);
            }
        }

        /// <summary>交付完整包。派生类须等待此任务完成再读取下一包。</summary>
        protected Task DeliverPacketAsync(ReadOnlyMemory<byte> packet)
        {
            PacketReceived?.Invoke(packet);
            return Volatile.Read(ref consumer)?.Invoke(packet) ?? Task.CompletedTask;
        }

        /// <summary>发送一个非空包。发送完成前调用方须保留其内容。</summary>
        public abstract Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default);

        /// <summary>释放底层连接并唤醒挂起的读写，每条物理连接只调用一次。</summary>
        protected abstract void CloseTransport();

        /// <summary>主动释放连接；与对端断开使用同一套关闭流程。</summary>
        public void Dispose() => Close();

        /// <summary>结束本次物理连接；关联的会话按自身恢复策略处理断开。</summary>
        public void Close() => Close("CONNECTION_CLOSED");

        /// <summary>
        /// 关闭连接：先关闭底层传输唤醒挂起的读写，再取消生命周期令牌，
        /// 最后清空事件订阅并只通知一次断开原因。重复调用是幂等的。
        /// </summary>
        /// <param name="reason">断开原因，传给 Disconnected 订阅方。</param>
        protected internal void Close(string reason)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try
            {
                CloseTransport();
            }
            finally
            {
                try
                {
                    lifetime.Cancel();
                }
                catch (AggregateException)
                {
                }

                lifetime.Dispose();
                var notify = Disconnected;
                Disconnected = null;
                PacketReceived = null;
                Session owner;
                lock (rpcGate)
                {
                    owner = session;
                    session = null;
                    Volatile.Write(ref consumer, null);
                }

                // 在外部断开回调前结束本连接的等待项。旧连接只能通知自己原先关联的会话。
                Outbound?.FailAllPending(reason);
                owner?.Lost(this, reason);
                notify?.Invoke(reason);
            }
        }
    }
}