using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 可选的接口方法配置，用于指定协议方法名或要求主线程分发。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    public sealed class RpcMethodAttribute : Attribute
    {
        /// <summary>自定义方法名；为空时使用方法名。</summary>
        public string Name { get; }

        /// <summary>入站调用在 Unity 主线程启动。Controller 级标记对全部 RPC 方法生效。</summary>
        public bool RunOnMainThread { get; set; }

        /// <summary>创建方法标记。</summary>
        public RpcMethodAttribute(string name = null)
        {
            Name = name;
        }
    }
}