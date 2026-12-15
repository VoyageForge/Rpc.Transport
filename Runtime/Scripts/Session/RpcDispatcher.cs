using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>每个逻辑会话的路由与调用编号，跨连接保留。</summary>
    internal sealed class RpcDispatcher
    {
        private readonly Session _session;
        private readonly RpcControllerRegistry _registry;
        internal Func<Func<Task<byte[]>>, CancellationToken, Task<byte[]>> DispatchOnMainThread { get; set; }

        internal RpcDispatcher(Session session, RpcControllerRegistry registry)
        {
            _session = session;
            _registry = registry ?? new RpcControllerRegistry();
            _registry.Seal();
        }

        internal void Validate()
        {
            if (_registry.RequiresMainThread && DispatchOnMainThread == null)
                throw new InvalidOperationException("主线程 RPC 需要将端点接入 Unity 主线程派发器。");
        }

        /// <summary>获取本端 Controller；RPC Controller 在交付前绑定当前会话。</summary>
        internal T Local<T>() where T : VoyageForge.Rpc.Executor.ControllerBase
        {
            T controller = _registry.Controllers.Local<T>();
            if (controller is RpcControllerBase rpc) rpc.SetSession(_session);
            return controller;
        }

        // 只给本端发出的请求编号。恢复时替换的是 RpcChannel，这个计数器随 Session 保留。
        private long _nextCallId;

        /// <summary>由生成的调用代理调用；TResponse 在编译期确定，避免运行时 Type 反射。</summary>
        internal Task<TResult> InvokeAsync<TArgs, TResult>(ulong methodId, TArgs args, CancellationToken ct = default)
        {
            long id = Interlocked.Increment(ref _nextCallId);
            var request = new Request<TArgs>(methodId, id, args);
            return SendAsync<TResult>(request.MethodId, request.CallId, RpcWire.Encode(request.Data), ct);
        }

        /// <summary>发送已序列化的请求正文，以强类型结果完成对应的等待项。</summary>
        internal Task<TResult> InvokeAsync<TResult>(ulong methodId, byte[] payload, CancellationToken ct = default)
            => SendAsync<TResult>(methodId, Interlocked.Increment(ref _nextCallId), payload, ct);

        private Task<TResult> SendAsync<TResult>(ulong methodId, long callId, byte[] body, CancellationToken ct)
        {
            var channel = _session.Lifetime.Channel;
            if (channel == null) return Task.FromException<TResult>(new IOException("Session 当前没有可用连接。"));
            return channel.SendAsync<TResult>(methodId, callId, body, ct);
        }

        /// <summary>在当前会话中按 MethodId 分发请求，返回成功标记和已编码的响应正文。</summary>
        internal async Task<(bool Success, byte[] Body)> ExecuteRequestAsync(Request<ReadOnlyMemory<byte>> request,
            CancellationToken ct)
        {
            if (!_registry.TryGet(request.MethodId, out RpcMethodDescriptor descriptor))
                return (false, RpcWire.Encode("METHOD_NOT_FOUND:0x" + request.MethodId.ToString("X16")));

            _session.NotifyInboundRequested(descriptor);

            if (descriptor.RunOnMainThread)
            {
                // 标记为主线程的方法：后台只负责解码参数，真正的 Controller 调用
                // 交给宿主（RpcUnityDispatcher）在主线程执行，避免直接碰 Unity API。
                var invoke = descriptor.PrepareMainThreadCall(_session, request, ct);
                return (true, await DispatchOnMainThread(invoke, ct).ConfigureAwait(false));
            }
            else
            {
                // 普通方法直接在当前接收线程执行，不阻塞读循环（await 期间下一包可继续派发）。
                return (true, await descriptor.Handler(_session, request, ct).ConfigureAwait(false));
            }
        }
    }
}
