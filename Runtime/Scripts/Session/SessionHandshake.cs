using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>在连接激活前接收握手帧和心跳，确认后由接入的会话接续同一个读循环。</summary>
    internal static class SessionHandshake
    {
        /// <summary>握手应答交给宿主事件队列。当前包的处理等到会话激活或连接释放才结束，下一包始终由同一个读循环接收。</summary>
        internal static Task<RpcWire.Frame> ReceiveHandshakeAsync(ConnectionBase transport, Task activation,
            bool expectOpen)
        {
            var received =
                new TaskCompletionSource<RpcWire.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = transport.Lifetime.Register(() =>
            {
                received.TrySetException(new EndOfStreamException("握手连接已关闭。"));
                closed.TrySetResult(true);
            });

            async Task Deliver(RpcWire.Frame frame)
            {
                received.TrySetResult(frame);
                await Task.WhenAny(activation, closed.Task).ConfigureAwait(false);
                registration.Dispose();
            }

            Task OnPacket(ReadOnlyMemory<byte> packet)
            {
                if (packet.IsEmpty) throw new InvalidDataException("RPC 消息包缺少操作码。");
                var op = (CmdOp)packet.Span[0];
                switch (op)
                {
                    case CmdOp.Ping:
                        return SessionHeartbeat.SendHeartbeatAsync(transport, CmdOp.Pong);
                    case CmdOp.Pong:
                        return Task.CompletedTask;
                    case CmdOp.SessionOpen when expectOpen:
                    case CmdOp.SessionReady when !expectOpen:
                    case CmdOp.ResumeBusy when !expectOpen:
                    case CmdOp.ResumeRejected when !expectOpen:
                        // 等宿主完成确认和回调交接后，原读循环才读取下一包。
                        return Deliver(new RpcWire.Frame(op, packet.Slice(1).ToArray()));
                    default:
                        throw new InvalidDataException("握手期间不能处理操作码：" + op);
                }
            }

            transport.ReceiveWith(OnPacket);
            return received.Task;
        }
    }
}
