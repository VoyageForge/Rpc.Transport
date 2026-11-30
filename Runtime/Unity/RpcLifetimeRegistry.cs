using System;
using System.Collections.Generic;
using UnityEngine;

namespace VoyageForge.Rpc.Transport.Unity
{
    /// <summary>持有单例创建的端点，宿主关闭时统一释放。</summary>
    internal sealed class RpcLifetimeRegistry
    {
        /// <summary>由本宿主创建、仍需在关闭时释放的端点集合。</summary>
        private readonly List<IDisposable> endpoints = new List<IDisposable>();

        /// <summary>宿主正在关闭；此时拒绝登记新端点，避免关闭过程中再创建连接。</summary>
        private bool stopping;

        /// <summary>登记宿主负责驱动的端点。</summary>
        public void Register(IDisposable endpoint)
        {
            if (stopping) throw new InvalidOperationException("TCP lifetime is inactive.");
            endpoints.Add(endpoint);
        }

        /// <summary>端点主动释放时从宿主中移除。</summary>
        public void Unregister(IDisposable endpoint) => endpoints.Remove(endpoint);

        /// <summary>组件重新启用时允许继续登记端点。</summary>
        internal void Enable() => stopping = false;

        /// <summary>
        /// 关闭阶段：先置为 stopping 拒绝新登记，再取出快照逐个释放。
        /// 单个端点释放失败只记录日志，不影响其它端点。
        /// </summary>
        internal void Shutdown()
        {
            stopping = true;
            var owned = endpoints.ToArray();
            endpoints.Clear();
            foreach (var endpoint in owned)
            {
                try
                {
                    endpoint.Dispose();
                }
                catch (Exception error)
                {
                    Debug.LogException(error);
                }
            }
        }
    }
}
