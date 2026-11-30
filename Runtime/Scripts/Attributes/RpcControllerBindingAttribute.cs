using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>选择本端接受 RPC 调用的 Controller，可重复声明。</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class RpcControllerBindingAttribute : Attribute
    {
        /// <summary>要接入本端 Session 的 Controller 类型；生成器据此装配路由与工厂。</summary>
        public Type ControllerType { get; }

        /// <summary>把一个 Controller 类型加入本端 Session 的入站路由。</summary>
        /// <param name="controllerType">带 RpcController 标记的 Controller 类型。</param>
        public RpcControllerBindingAttribute(Type controllerType) => ControllerType = controllerType;
    }
}