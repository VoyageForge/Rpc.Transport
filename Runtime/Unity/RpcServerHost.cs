using System;
using UnityEngine;

namespace VoyageForge.Rpc.Transport.Unity
{
    /// <summary>服务端场景宿主。禁用时关闭自己创建的端点，独立拨号端由派发器托管。</summary>
    public abstract class RpcServerHost : MonoBehaviour
    {
        private readonly RpcLifetimeRegistry owned = new RpcLifetimeRegistry();

        protected virtual void ConfigureSessions(RpcServer server) { }

        protected void Track<T>(RpcPeer<T> endpoint) where T : Session
        {
            if (!isActiveAndEnabled) throw new InvalidOperationException("服务端宿主已停用。");
            owned.Register(endpoint);
            endpoint.Released += owned.Unregister;
        }

        protected virtual void OnEnable() => owned.Enable();
        protected virtual void OnDisable() => owned.Shutdown();
    }
}
