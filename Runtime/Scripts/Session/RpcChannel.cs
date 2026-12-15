using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>一次绑定的 RPC 收发状态。重连时整条通道替换，旧调用只使用原连接。</summary>
    internal sealed class RpcChannel
    {
        internal ConnectionBase Connection { get; }
        private readonly SessionLifetime lifetime;
        private readonly InboundCalls inbound;
        private readonly OutboundCalls outbound;
        private readonly SessionHeartbeat heartbeat;
        private const int CloseTimeoutMs = 2000;
        private volatile TaskCompletionSource<bool> acknowledged;

        internal RpcChannel(ConnectionBase connection, SessionLifetime lifetime, RpcDispatcher dispatcher)
        {
            Connection = connection;
            this.lifetime = lifetime;
            inbound = new InboundCalls(dispatcher, connection);
            outbound = new OutboundCalls(connection);
            heartbeat = new SessionHeartbeat(connection);
        }

        internal void Start(int idle, int timeout)
        {
            heartbeat.MarkFrameReceived();
            Connection.ReceiveWith(DispatchRpcAsync, OnDisconnected);
            _ = Task.Run(() => heartbeat.MonitorHeartbeatAsync(idle, timeout, Connection.Lifetime));
        }

        private void OnDisconnected(string reason)
        {
            acknowledged?.TrySetResult(false);
            outbound.FailAllPending(reason);
            lifetime.Lost(Connection, reason);
        }

        internal Task<TResult> SendAsync<TResult>(ulong methodId, long callId, byte[] body, CancellationToken ct) =>
            outbound.SendAsync<TResult>(methodId, callId, body, ct);

        internal Task<bool> SendCloseAsync() => SendControlAsync(CmdOp.SessionClose);

        // 关闭确认只属于发出请求的通道。写入和等待确认共用同一截止时间。
        internal async Task<bool> RequestCloseAsync()
        {
            acknowledged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ack = acknowledged.Task;
            var deadline = Task.Delay(CloseTimeoutMs);
            var sent = SendCloseAsync();
            if (await Task.WhenAny(sent, deadline).ConfigureAwait(false) != sent || !await sent.ConfigureAwait(false))
                return false;
            return await Task.WhenAny(ack, deadline).ConfigureAwait(false) == ack && await ack.ConfigureAwait(false);
        }

        internal async Task ReplyToCloseAsync()
        {
            var reply = SendControlAsync(CmdOp.SessionClosed);
            await Task.WhenAny(reply, Task.Delay(CloseTimeoutMs)).ConfigureAwait(false);
            // 同时发起关闭时，对端的请求也表明它已进入终态。
            acknowledged?.TrySetResult(true);
        }

        // 关闭期间的网络故障按“未确认”处理，同时观察迟到的写异常。
        private async Task<bool> SendControlAsync(CmdOp op)
        {
            try { await Connection.SendAsync(op, null).ConfigureAwait(false); return true; }
            catch (Exception) { return false; }
        }

        /// <summary>RPC 使用交付本包的物理连接收发响应，读循环可继续处理反向调用。</summary>
        private async Task DispatchRpcAsync(ReadOnlyMemory<byte> packet)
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
                    if (op == CmdOp.SessionClosed) acknowledged?.TrySetResult(true);
                    else await lifetime.ReceiveCloseAsync(this).ConfigureAwait(false);
                    break;
                case CmdOp.Ping:
                    await SessionHeartbeat.SendHeartbeatAsync(Connection, CmdOp.Pong).ConfigureAwait(false);
                    break;
                case CmdOp.Pong:
                    break;
                case CmdOp.RpcResponse:
                    outbound.HandleResponse(payload);
                    break;
                case CmdOp.RpcRequest:
                    // Controller 可以反向调用对端；读循环继续接收该调用的响应。
                    _ = inbound.HandleRequestAsync(RpcWire.ReadRequest(payload), Connection.Lifetime);
                    break;
                case CmdOp.RpcCancel:
                    inbound.HandleCancel(payload);
                    break;
                default:
                    throw new InvalidDataException("当前连接状态不能处理操作码：" + op);
            }
        }
    }
}
