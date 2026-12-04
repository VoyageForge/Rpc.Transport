using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>声明一个 RPC API 契约及其协议名称。调用端根据此名称生成代理。</summary>
    [AttributeUsage(AttributeTargets.Interface, Inherited = false)]
    public sealed class RpcInterfaceAttribute : Attribute
    {
        /// <summary>协议控制器名称；未指定时使用接口名去掉 I 前缀及末尾 Api。</summary>
        public string Name { get; }

        /// <summary>创建 RPC 契约标记。</summary>
        /// <param name="name">可选协议名称；为空时由生成器根据接口名推导。</param>
        public RpcInterfaceAttribute(string name = null) { Name = name; }
    }
}
