using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 标记由源代码生成器扩展的 Session 子类。
    /// 生成器提供公开构造函数，为每个实例装配 Controller 路由并注册远端代理。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class RpcSessionAttribute : Attribute { }
}