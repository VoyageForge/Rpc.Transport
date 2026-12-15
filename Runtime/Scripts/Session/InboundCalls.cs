using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>本绑定收到的 RPC。按 CallId 处理取消，始终沿收到请求的连接回包。</summary>
    internal sealed class InboundCalls
    {
        private readonly RpcDispatcher _dispatcher;
        private readonly ConnectionBase _transport;

        internal InboundCalls(RpcDispatcher dispatcher, ConnectionBase transport)
        {
            _dispatcher = dispatcher;
            _transport = transport;
        }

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

        /// <summary>为远端调用建立独立取消作用域，执行 Controller 并返回带相同 CallId 的响应。</summary>
        internal async Task HandleRequestAsync(Request<ReadOnlyMemory<byte>> request, CancellationToken sessionToken)
        {
            CancellationTokenSource requestLifetime = null;
            byte[] body;
            bool success = false;
            try
            {
                requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
                RegisterActiveCall(request.CallId, requestLifetime);

                (success, body) = await _dispatcher.ExecuteRequestAsync(request, requestLifetime.Token).ConfigureAwait(false);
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
        internal void HandleCancel(ReadOnlyMemory<byte> payload)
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

        /// <summary>发送当前入站调用的结果；连接关闭时结束回包。</summary>
        private async Task SendResponseAsync(long callId, bool success, byte[] body, CancellationToken sessionToken)
        {
            try
            {
                await _transport.SendAsync
                    (
                        CmdOp.RpcResponse,
                        body,
                        sessionToken,
                        RpcWire.CallPrefix(callId, success)
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
