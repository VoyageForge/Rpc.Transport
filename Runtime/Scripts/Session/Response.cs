using System;
using System.IO;
using System.Threading.Tasks;
using MemoryPack;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 一次出站请求收到的响应数据。
    /// 成功时 <see cref="Data"/> 为反序列化后的业务结果、<see cref="Error"/> 为 null；
    /// 失败时 <see cref="Data"/> 为默认值、<see cref="Error"/> 为对端返回的错误文本。
    /// </summary>
    /// <typeparam name="T">调用方在编译期声明的返回类型；无返回值时使用 <see cref="RpcUnit"/>。</typeparam>
    public readonly struct Response<T>
    {
        /// <summary>本次调用的方法编号，用于诊断与日志定位。</summary>
        public readonly ulong MethodId;

        /// <summary>本次调用的关联编号，与发出请求时的 CallId 相同。</summary>
        public readonly long CallId;

        /// <summary>成功时的业务结果；失败时为 default。</summary>
        public readonly T Data;

        /// <summary>失败时的错误文本；成功时为 null。</summary>
        public readonly string Error;

        /// <summary>由 <see cref="PendingCall{T}"/> 在响应到达后构造。</summary>
        /// <param name="methodId">方法编号。</param>
        /// <param name="callId">调用关联编号。</param>
        /// <param name="data">业务结果，失败时传 default。</param>
        /// <param name="error">错误文本，成功时传 null。</param>
        internal Response(ulong methodId, long callId, T data, string error)
        {
            MethodId = methodId;
            CallId = callId;
            Data = data;
            Error = error;
        }
    }

    /// <summary>
    /// 一个等待中的出站调用的非泛型视图。
    /// 让 Session 可以把不同返回类型的等待项放进同一个字典统一管理。
    /// </summary>
    internal interface IPendingCall
    {
        /// <summary>用收到的响应正文完成等待项：成功解出结果，失败登记错误。</summary>
        /// <param name="frame">响应 payload：CallId(8) + 状态字节(1) + 正文。</param>
        void Complete(ReadOnlyMemory<byte> frame);

        /// <summary>以连接层错误（断线、心跳超时等）结束等待项。</summary>
        /// <param name="reason">断开原因文本。</param>
        void Fail(string reason);
    }

    /// <summary>
    /// 单个出站调用的等待项：把对端的 RpcResponse 转换成 <see cref="Response{T}"/> 或异常。
    /// 每个调用独立持有一个 <see cref="Source"/>，由接收线程完成、由调用方 await。
    /// </summary>
    /// <typeparam name="T">本次调用期望的返回类型；无返回值时为 <see cref="RpcUnit"/>。</typeparam>
    internal sealed class PendingCall<T> : IPendingCall
    {
        /// <summary>
        /// 等待项完成源。使用异步续体（RunContinuationsAsynchronously），
        /// 避免接收线程在 SetResult 时直接执行调用方的后续逻辑而阻塞读循环。
        /// </summary>
        internal readonly TaskCompletionSource<Response<T>> Source =
            new TaskCompletionSource<Response<T>>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>发起请求时的方法编号，仅用于构造响应对象和诊断。</summary>
        private readonly ulong _method;

        /// <summary>发起请求时分配的 CallId，响应按它匹配回本等待项。</summary>
        private readonly long _id;

        /// <summary>为一次调用创建等待项；此时不会立刻完成。</summary>
        /// <param name="method">方法编号。</param>
        /// <param name="id">本次调用的 CallId。</param>
        internal PendingCall(ulong method, long id)
        {
            _method = method;
            _id = id;
        }

        /// <summary>以会话层错误结束等待项，调用方 await 时收到 <see cref="RpcSessionException"/>。</summary>
        /// <param name="reason">断开或取消原因。</param>
        public void Fail(string reason) => Source.TrySetException(new RpcSessionException(reason));

        /// <summary>
        /// 解析响应正文并完成等待项。正文布局为 CallId(8 字节) + 状态字节(1) + MemoryPack 正文：
        /// 状态 0 表示失败，正文是 MemoryPack 字符串错误信息；状态 1 表示成功，正文是结果 DTO。
        /// 其它状态值说明对端违反协议（版本不一致或实现错误），这里抛出异常以便快速暴露问题。
        /// 解析期间的任何异常都会转成等待项的异常，不会重复完成或死锁。
        /// </summary>
        /// <param name="frame">响应 payload，前 9 字节为 CallId 与状态，之后是正文。</param>
        public void Complete(ReadOnlyMemory<byte> frame)
        {
            try
            {
                // 索引 8 是第 9 个字节：前 8 字节是 CallId，第 9 字节是状态位。
                // 注意它是 byte（0–255），本端写入只会是 0/1，但读端不能假设对端一定合法。
                if (frame.Span[8] == 0)
                {
                    // 失败：正文是 MemoryPack 编码的错误字符串；对端未提供文本时用通用错误码兜底。
                    string error = MemoryPackSerializer.Deserialize<string>(frame.Span.Slice(9));

                    Source.TrySetResult(new Response<T>(_method, _id, default, error ?? "RPC_FAILED"));

                    return;
                }

                // 只接受 0/1 两个状态；其它值代表协议不一致（例如旧版本或第三方实现）。
                if (frame.Span[8] != 1) 
                    throw new InvalidDataException("Unknown response status.");

                // 成功：无返回值的方法不反序列化正文，直接给出 RpcUnit 默认值。
                T value = typeof(T) == typeof(RpcUnit)
                    ? default
                    : MemoryPackSerializer.Deserialize<T>(frame.Span.Slice(9));

                Source.TrySetResult(new Response<T>(_method, _id, value, null));
            }
            catch (Exception error)
            {
                Source.TrySetException(error);
            }
        }
    }
}