using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>
    /// 声明当前 Session 拥有的一个远端 API。可重复使用以组合不同 API。
    /// 生成器会为每个契约生成代理，并在 Session 构造时注册到本地代理表。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class RpcApiAttribute : Attribute
    {
        /// <summary>当前 Session 要暴露为远端调用入口的契约接口。</summary>
        public Type ContractType { get; }

        /// <summary>声明一个 Session API。</summary>
        /// <param name="contractType">带 RpcInterface 标记的接口类型。</param>
        public RpcApiAttribute(Type contractType)
        {
            ContractType = contractType ?? throw new ArgumentNullException(nameof(contractType));
        }
    }
}