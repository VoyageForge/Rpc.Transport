using System;
using UnityEngine;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport.Unity
{
    /// <summary>挂到场景根对象的 TCP 服务端宿主，按 Kind 注册入站会话。</summary>
    [DefaultExecutionOrder(-900)]
    [DisallowMultipleComponent]
    public class TcpRpcServerHost : RpcServerHost
    {
        [SerializeField, Min(1), Tooltip("每个握手等待阶段的超时（毫秒）")]
        private int handshakeTimeoutMilliseconds = RpcServer.DefaultHandshakeTimeoutMilliseconds;

        private static TcpRpcServerHost instance;
        public static TcpRpcServerHost Instance => instance != null ? instance :
            throw new InvalidOperationException("请先添加 TcpRpcServerHost。");

        protected virtual void Awake()
        {
            if (instance != null && instance != this)
            {
                enabled = false;
                Destroy(this);
                return;
            }
            instance = this;
            DontDestroyOnLoad(gameObject);
        }

        protected virtual void OnDestroy()
        {
            if (instance == this) instance = null;
        }

        public TcpServer CreateServer(int retentionMilliseconds = 30000)
        {
            var server = new TcpServer(retentionMilliseconds);
            try
            {
                server.HandshakeTimeoutMilliseconds = handshakeTimeoutMilliseconds;
                Track(server);
                ConfigureSessions(server);
                RpcUnityDispatcher.Instance.Attach(server, server.Events);
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }
    }
}
