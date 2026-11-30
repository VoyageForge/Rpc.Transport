using System;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>手动组织 Controller 注册的基类。使用 RpcControllerBinding 的 Session 由生成器直接装配。</summary>
    public abstract class RpcControllerCatalog
    {
        /// <summary>
        /// 创建一个新的注册表，并把本目录登记的所有 Controller 写入。
        /// 每个会话应各自调用一次，得到独立的注册表与执行器。
        /// </summary>
        /// <param name="controllerFactory">按 Controller 类型创建实例的委托。</param>
        /// <returns>已装配方法路由的注册表。</returns>
        public RpcControllerRegistry CreateRegistry(Func<Type, RpcControllerBase> controllerFactory)
        {
            var registry = new RpcControllerRegistry();
            Register(registry, controllerFactory);
            return registry;
        }

        /// <summary>多个程序集可依次将本端 Controller 加入同一个注册表。</summary>
        public abstract void Register(RpcControllerRegistry registry, Func<Type, RpcControllerBase> controllerFactory);
    }
}
