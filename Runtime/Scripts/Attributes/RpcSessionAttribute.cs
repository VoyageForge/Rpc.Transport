using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 标记由源代码生成器扩展的 Session 子类。
    /// 生成器会为它补上私有构造函数、Create 工厂、远端代理注册与 Controller 装配；
    /// 因此这类 Session 不能手写构造函数或同名 Create 成员。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class RpcSessionAttribute : Attribute { }
}