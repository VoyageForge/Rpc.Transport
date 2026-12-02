using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>一条绑定发起的全部 RPC。登记等待项，匹配响应，在取消或断线时结束等待。</summary>
    internal sealed class OutboundCalls
    {
        private readonly ConnectionBase _transport;

        internal OutboundCalls(ConnectionBase transport) => _transport = transport;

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
                _transport.Lifetime.ThrowIfCancellationRequested();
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
                CancellationToken token = _transport.Lifetime;
                byte[] payload =
                    RpcWire.CallPrefix(callId);
                await _transport.SendAsync(CmdOp.RpcCancel, payload, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>从响应前缀读取 CallId，取出等待项并按该调用声明的返回类型解码。</summary>
        internal void HandleResponse(ReadOnlyMemory<byte> payload)
        {
            // 响应前缀固定 9 字节：CallId(8) + 状态(1)，不足说明对端实现或版本不一致。
            if (payload.Length < 9) throw new InvalidDataException("Incomplete response prefix.");

            long id = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(payload.Span);

            // 找不到等待项说明调用已被取消或等待方已离开，直接丢弃这条迟到响应。
            if (_pending.TryRemove(id, out var pending))
                pending.Complete(payload);
        }

        /// <summary>以同一个关闭原因结束仍在等待网络响应的出站请求。</summary>
        internal void FailAllPending(string error)
        {
            foreach (long callId in _pending.Keys)
            {
                if (_pending.TryRemove(callId, out IPendingCall completion))
                    completion.Fail(error);
            }
        }
    }
}
