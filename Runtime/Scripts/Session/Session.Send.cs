using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        // 只给本端发出的请求编号。恢复时替换的是 SessionBinding，这个计数器随 Session 保留。
        private long _nextCallId;

        /// <summary>由生成的调用代理调用；TResponse 在编译期确定，避免运行时 Type 反射。</summary>
        public Task<TResult> InvokeAsync<TArgs, TResult>(ulong methodId, TArgs args, CancellationToken ct = default)
        {
            long id = Interlocked.Increment(ref _nextCallId);
            var request = new Request<TArgs>(methodId, id, args);
            return SendAsync<TResult>(request.MethodId, request.CallId, RpcWire.Encode(request.Data), ct);
        }

        /// <summary>发送已序列化的请求正文，以强类型结果完成对应的等待项。</summary>
        public Task<TResult> InvokeAsync<TResult>(ulong methodId, byte[] payload, CancellationToken ct = default)
            => SendAsync<TResult>(methodId, Interlocked.Increment(ref _nextCallId), payload, ct);

        private Task<TResult> SendAsync<TResult>(ulong methodId, long callId, byte[] body, CancellationToken ct)
        {
            SessionBinding connection;
            lock (_connectionGate) connection = _connection?.Started == true ? _connection : null;
            if (connection == null) return Task.FromException<TResult>(new IOException("Session 当前没有可用连接。"));
            return connection.SendAsync<TResult>(methodId, callId, body, ct);
        }

        internal sealed partial class SessionBinding
        {
            /// <summary>
            /// 本代次所有等待中的出站调用，键为 CallId。
            /// 响应帧、取消帧和断线通知都通过它找到对应的等待项。
            /// </summary>
            private readonly ConcurrentDictionary<long, IPendingCall> _pending =
                new ConcurrentDictionary<long, IPendingCall>();

            /// <summary>为本次请求登记等待项，串行写入整帧，并用 CallId 匹配响应、取消或关闭通知。</summary>
            internal async Task<TResult> SendAsync<TResult>(ulong methodId, long callId, byte[] body,
                CancellationToken ct)
            {
                if (methodId == 0) throw new ArgumentOutOfRangeException(nameof(methodId));
                ct.ThrowIfCancellationRequested();

                // 先登记等待项再写请求，避免响应比等待项先到而丢失。
                var completion = new PendingCall<TResult>(methodId, callId);
                if (!_pending.TryAdd(callId, completion)) throw new InvalidOperationException("Duplicate CallId.");
                try
                {
                    _connectionToken.ThrowIfCancellationRequested();
                    await _transport.SendAsync(CmdOp.RpcRequest, body, ct,
                        RpcWire.RequestPrefix(methodId, callId)).ConfigureAwait(false);

                    // 本地取消时：通知对端停止执行，并让等待项以取消结束。
                    using (ct.Register(() =>
                           {
                               // 本地取消等待的同时通知对端取消正在执行的同一个 CallId。
                               _ = SendCancelAsync(callId);
                               completion.Source.TrySetCanceled(ct);
                           }))
                    {
                        var response = await completion.Source.Task.ConfigureAwait(false);
                        if (response.Error != null) throw new RpcSessionException(response.Error);
                        return response.Data;
                    }
                }
                finally
                {
                    // 无论成功、失败还是取消，等待项都必须移除，避免字典泄漏。
                    _pending.TryRemove(callId, out _);
                }
            }

            /// <summary>尽力通知对端取消请求；连接关闭时允许取消帧发送失败。</summary>
            private async Task SendCancelAsync(long callId)
            {
                try
                {
                    CancellationToken token = _connectionToken;
                    byte[] payload =
                        RpcWire.CallPrefix(callId);
                    await _transport.SendAsync(CmdOp.RpcCancel, payload, token).ConfigureAwait(false);
                }
                catch (Exception)
                {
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

            /// <summary>
            /// 发送一个空正文的心跳帧（Ping/Pong）。
            /// 心跳不需要前缀，正文为空；失败由调用方决定是否关闭连接。
            /// </summary>
            /// <param name="connection">本代次的物理连接。</param>
            /// <param name="op">Ping 或 Pong。</param>
            /// <param name="ct">写锁等待使用的取消令牌。</param>
            private static Task SendHeartbeatAsync(ConnectionBase connection, CmdOp op, CancellationToken ct = default) =>
                connection.SendAsync(op, Array.Empty<byte>(), ct);

            /// <summary>以同一个关闭原因结束仍在等待网络响应的出站请求。</summary>
            private void FailAllPending(string error)
            {
                foreach (long callId in _pending.Keys)
                {
                    if (_pending.TryRemove(callId, out IPendingCall completion))
                        completion.Fail(error);
                }
            }
        }
    }
}
