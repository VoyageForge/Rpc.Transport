using System;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Executor;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>由源代码生成器创建的本地 RPC 方法描述，注册到当前 Session 使用的注册表。</summary>
    public class RpcMethodDescriptor
    {
        /// <summary>由协议名称和方法签名计算得到的 FNV-1a 64 位编号。</summary>
        public ulong MethodId { get; set; }

        /// <summary>协议 Controller 名称，与调用方 RpcInterface 的名称对应。</summary>
        public string ControllerName { get; set; }

        /// <summary>协议方法名称，与调用方接口方法名或 RpcMethod 自定义名称对应。</summary>
        public string MethodName { get; set; }

        /// <summary>仅用于诊断和日志展示的方法参数签名，不参与运行时查找。</summary>
        public string Signature { get; set; }

        /// <summary>生成器为主线程方法安装此工厂。后台解码参数，返回待主线程启动的调用。</summary>
        public Func<Session, Request<ReadOnlyMemory<byte>>, CancellationToken, Func<Task<byte[]>>> PrepareMainThreadCall
        {
            get;
            set;
        }

        /// <summary>是否标记为必须在主线程执行；由生成器根据方法上的特性决定。</summary>
        public bool RunOnMainThread => PrepareMainThreadCall != null;

        /// <summary>执行本地 Controller 方法；payload 由生成的强类型 Dispatcher 反序列化。</summary>
        public Func<Session, Request<ReadOnlyMemory<byte>>, CancellationToken, Task<byte[]>> Handler { get; set; }
    }


    public class MethodDescriptor
    {
        /// <summary>由协议名称和方法签名计算得到的 FNV-1a 64 位编号。</summary>
        public ulong MethodId { get; set; }

        /// <summary>协议 Controller 名称，与调用方 RpcInterface 的名称对应。</summary>
        public string ControllerName { get; set; }

        /// <summary>协议方法名称，与调用方接口方法名或 RpcMethod 自定义名称对应。</summary>
        public string MethodName { get; set; }

        /// <summary>仅用于诊断和日志展示的方法参数签名，不参与运行时查找。</summary>
        public string Signature { get; set; }
    }


    public sealed class RpcExecutor<C, D> : LocalExecutor where C : ControllerBase where D : MethodDescriptor
    {
        
    }
}