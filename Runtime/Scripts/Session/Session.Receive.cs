using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        internal sealed partial class SessionBinding
        {
            /// <summary>
            /// 保护入站调用取消表的锁。
            /// 取消帧与 Controller 执行可能来自不同线程，登记/移除都必须串行。
            /// </summary>
            private readonly object _activeCallsGate = new object();

            /// <summary>
            /// 正在执行的入站请求：CallId → 本次执行的取消源。
            /// 同一 CallId 可能对应多个执行（客户端可能重发），因此值是列表。
            /// </summary>
            private readonly
                System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<CancellationTokenSource>>
                _activeCalls =
                    new System.Collections.Generic.Dictionary<long,
                        System.Collections.Generic.List<CancellationTokenSource>>();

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

                Func<RpcWire.Frame, Task> open = null, reply = null;
                if (expectOpen) open = Deliver;
                else reply = Deliver;
                transport.ReceiveWith(packet => DispatchAsync(transport, packet, null, open, reply));
                return received.Task;
            }

            /// <summary>握手与会话共用操作码分发，TCP 只负责交付完整的消息包。</summary>
            /// <param name="source">收到消息的物理连接。</param>
            /// <param name="packet">完整消息包：操作码 + 正文。</param>
            /// <param name="connection">已激活的绑定；握手阶段为 null。</param>
            /// <param name="onOpen">握手阶段接收 SessionOpen 的回调。</param>
            /// <param name="onReply">握手阶段接收会话应答（Ready/Rejected/Busy）的回调。</param>
            private static async Task DispatchAsync(ConnectionBase source, ReadOnlyMemory<byte> packet,
                SessionBinding connection, Func<RpcWire.Frame, Task> onOpen, Func<RpcWire.Frame, Task> onReply)
            {
                if (packet.IsEmpty) throw new InvalidDataException("RPC 消息包缺少操作码。");
                var op = (CmdOp)packet.Span[0];
                var payload = packet.Slice(1);
                connection?.MarkFrameReceived();
                switch (op)
                {
                    case CmdOp.Ping:
                        await SendHeartbeatAsync(source, CmdOp.Pong).ConfigureAwait(false);
                        break;
                    case CmdOp.Pong:
                        break;
                    case CmdOp.SessionOpen when onOpen != null:
                        // 服务端选择 Session 的操作在宿主线程执行，确认完成后才交付 socket。
                        await onOpen(new RpcWire.Frame(op, payload.ToArray())).ConfigureAwait(false);
                        break;
                    case CmdOp.SessionReady when onReply != null:
                    case CmdOp.ResumeBusy when onReply != null:
                    case CmdOp.ResumeRejected when onReply != null:
                        await onReply(new RpcWire.Frame(op, payload.ToArray())).ConfigureAwait(false);
                        break;
                    case CmdOp.RpcResponse when connection != null:
                        connection.HandleResponse(payload);
                        break;
                    case CmdOp.RpcRequest when connection != null:
                        // Controller 可以反向调用对端；读循环继续接收该调用的响应。
                        _ = connection.HandleRequestAsync(RpcWire.ReadRequest(payload), connection._connectionToken);
                        break;
                    case CmdOp.RpcCancel when connection != null:
                        connection.HandleCancel(payload);
                        break;
                    default:
                        throw new InvalidDataException("当前连接状态不能处理操作码：" + op);
                }
            }

            /// <summary>从响应前缀读取 CallId，取出等待项并按该调用声明的返回类型解码。</summary>
            private void HandleResponse(ReadOnlyMemory<byte> payload)
            {
                // 响应前缀固定 9 字节：CallId(8) + 状态(1)，不足说明对端实现或版本不一致。
                if (payload.Length < 9) throw new InvalidDataException("Incomplete response prefix.");

                long id = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(payload.Span);

                // 找不到等待项说明调用已被取消或等待方已离开，直接丢弃这条迟到响应。
                if (_pending.TryRemove(id, out var pending))
                    pending.Complete(payload);
            }

            /// <summary>为远端调用建立独立取消作用域，执行 Controller 并返回带相同 CallId 的响应。</summary>
            private async Task HandleRequestAsync(Request<ReadOnlyMemory<byte>> request, CancellationToken sessionToken)
            {
                CancellationTokenSource requestLifetime = null;
                byte[] body;
                bool success = false;
                try
                {
                    requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                    RegisterActiveCall(request.CallId, requestLifetime);

                    if (!_owner._registry.TryGet(request.MethodId, out RpcMethodDescriptor descriptor))
                    {
                        body = RpcWire.Encode("METHOD_NOT_FOUND:0x" + request.MethodId.ToString("X16"));
                    }
                    else
                    {
                        var ct = requestLifetime.Token;
                        if (descriptor.RunOnMainThread)
                        {
                            // 标记为主线程的方法：后台只负责解码参数，真正的 Controller 调用
                            // 交给宿主（RpcNetworkManager）在主线程执行，避免直接碰 Unity API。
                            var invoke = descriptor.PrepareMainThreadCall(_owner, request, ct);
                            body = await _owner.DispatchOnMainThread(invoke, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            // 普通方法直接在当前接收线程执行，不阻塞读循环（await 期间下一包可继续派发）。
                            body = await descriptor.Handler(_owner, request, ct).ConfigureAwait(false);
                        }
                        success = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    body = RpcWire.Encode("CANCELLED");
                }
                catch (Exception error)
                {
                    body = RpcWire.Encode("RPC_EXECUTION_FAILED: " + error.Message);
                }
                finally
                {
                    if (requestLifetime != null)
                    {
                        UnregisterActiveCall(request.CallId, requestLifetime);
                        requestLifetime.Dispose();
                    }
                }

                await SendResponseAsync(request.CallId, success, body, sessionToken).ConfigureAwait(false);
            }

            /// <summary>校验取消帧长度，通知对应的入站请求停止执行。</summary>
            private void HandleCancel(ReadOnlyMemory<byte> payload)
            {
                if (payload.Length != 8) throw new InvalidDataException("Invalid cancel prefix.");
                CancelActiveCalls(System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(payload.Span));
            }

            /// <summary>记录入站请求的取消源，同一 CallId 下的执行可一起取消。</summary>
            private void RegisterActiveCall(long callId, CancellationTokenSource requestLifetime)
            {
                lock (_activeCallsGate)
                {
                    if (!_activeCalls.TryGetValue(callId,
                            out System.Collections.Generic.List<CancellationTokenSource> requests))
                    {
                        requests = new System.Collections.Generic.List<CancellationTokenSource>();
                        _activeCalls.Add(callId, requests);
                    }

                    requests.Add(requestLifetime);
                }
            }

            /// <summary>移除已结束的入站执行，并清理空的取消源列表。</summary>
            private void UnregisterActiveCall(long callId, CancellationTokenSource requestLifetime)
            {
                lock (_activeCallsGate)
                {
                    if (!_activeCalls.TryGetValue(callId,
                            out System.Collections.Generic.List<CancellationTokenSource> requests))
                        return;

                    requests.Remove(requestLifetime);
                    if (requests.Count == 0)
                        _activeCalls.Remove(callId);
                }
            }

            /// <summary>在锁内取得取消源快照，再在锁外运行可能重入的取消回调。</summary>
            private void CancelActiveCalls(long callId)
            {
                CancellationTokenSource[] requests;
                lock (_activeCallsGate)
                {
                    if (!_activeCalls.TryGetValue(callId,
                            out System.Collections.Generic.List<CancellationTokenSource> active))
                        return;
                    requests = active.ToArray();
                }

                // 取消回调可能重入 Session，因此在锁外调用 Cancel。
                foreach (CancellationTokenSource request in requests)
                {
                    try
                    {
                        request.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
    }
}
