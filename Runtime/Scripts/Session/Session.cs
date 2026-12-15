using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Tcp;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>可接管消息连接的双向 RPC Session。网络路由只使用 MethodId，业务 Payload 使用 MemoryPack。</summary>
    public abstract partial class Session : IDisposable
    {
        internal SessionLifetime Lifetime { get; }
        internal RpcDispatcher Dispatcher { get; }

        /// <summary>默认允许的单帧最大负载长度：1 MiB。</summary>
        public const int DefaultMaxFrameBytes = 1024 * 1024;

        /// <summary>本会话接收帧的长度上限，构造时固定并交给分帧层使用。</summary>
        internal int MaxFrameBytes { get; }

        /// <summary>本端 Session 子类声明的远端契约代理，类型 → 代理实例，构造时登记一次。</summary>
        private readonly System.Collections.Generic.Dictionary<Type, object> _remoteApis =
            new System.Collections.Generic.Dictionary<Type, object>();

        protected Session(RpcControllerRegistry registry, int maxFrameBytes = DefaultMaxFrameBytes)
        {
            if (maxFrameBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));
            MaxFrameBytes = maxFrameBytes;
            Dispatcher = new RpcDispatcher(this, registry);
            Lifetime = new SessionLifetime(this);
        }

        /// <summary>当前 Session 独有的应用上下文存储。RPC 框架不解释其中的键和值，也不内置鉴权。</summary>
        public ConcurrentDictionary<string, object> Blackboard { get; } =
            new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        /// <summary>
        /// 收到入站 RPC 时触发（已解析出方法描述符之后、真正调用 Controller 之前）。
        ///
        /// <para>
        /// 宿主可按会话订阅它，用来打「来自某一端的操作」日志
        /// （例如 FieldOps 对中控 / 客户端发起的操作）。订阅者抛出的异常不会影响请求处理。
        /// </para>
        /// </summary>
        public event Action<RpcMethodDescriptor> InboundRequested;

        /// <summary>取得当前会话为指定远端契约创建的代理。</summary>
        public TApi Remote<TApi>() where TApi : class
        {
            if (_remoteApis.TryGetValue(typeof(TApi), out object proxy)) return (TApi)proxy;
            throw new InvalidOperationException(GetType().Name + " 未声明远端契约 " + typeof(TApi).FullName);
        }

        /// <summary>由生成的 Session 构造函数在连接启动前注册一次。</summary>
        protected void RegisterRemote<TApi>(TApi proxy) where TApi : class
        {
            _remoteApis.Add(typeof(TApi), proxy ?? throw new ArgumentNullException(nameof(proxy)));
        }

        /// <summary>取得本端 Controller，RPC Controller 交付前绑定当前会话。</summary>
        public T Local<T>() where T : VoyageForge.Rpc.Executor.ControllerBase => Dispatcher.Local<T>();

        /// <summary>强类型代理的出站入口。</summary>
        public Task<TResult> InvokeAsync<TArgs, TResult>(ulong methodId, TArgs args, CancellationToken ct = default)
            => Dispatcher.InvokeAsync<TArgs, TResult>(methodId, args, ct);

        /// <summary>发送已序列化的请求正文。</summary>
        public Task<TResult> InvokeAsync<TResult>(ulong methodId, byte[] payload, CancellationToken ct = default)
            => Dispatcher.InvokeAsync<TResult>(methodId, payload, ct);

        /// <summary>
        /// 通知入站请求订阅者；订阅者异常不能影响请求处理。
        /// </summary>
        /// <param name="descriptor">命中的本地方法描述符。</param>
        internal void NotifyInboundRequested(RpcMethodDescriptor descriptor)
        {
            Action<RpcMethodDescriptor> listeners = InboundRequested;

            if (listeners == null) return;

            try
            {
                listeners(descriptor);
            }
            catch (Exception)
            {
            }
        }

        // 普通 Session 使用空介绍；泛型 Session 按注册类型读取业务正文。
        internal virtual void ReceiveHello(ReadOnlySpan<byte> payload, bool resume)
        {
            if (!payload.IsEmpty) throw new InvalidDataException("此会话未声明 Hello 类型。");
        }

        /// <summary>连续多久没有收到完整帧时发出 Ping。默认 15 秒，派生会话可在 Attach 前覆写。</summary>
        protected virtual int HeartbeatIdleMilliseconds => 15000;

        /// <summary>从开始发送 Ping 起，最多等待对端活动的时间。默认 10 秒，包含等待写锁的时间。</summary>
        protected virtual int HeartbeatTimeoutMilliseconds => 10000;
        internal (int Idle, int Timeout) Heartbeat => (HeartbeatIdleMilliseconds, HeartbeatTimeoutMilliseconds);

        /// <summary>直接绑定一条普通连接；需要恢复握手时由端点负责绑定。</summary>
        public void Attach(TcpClient client)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            Attach(new TcpConnection(client, MaxFrameBytes));
        }

        /// <summary>接管一条消息连接，启动 RPC 收发与心跳。</summary>
        public void Attach(ConnectionBase connection)
        {
            Lifetime.Attach(connection, 0, false);
            NotifyConnected();
        }
    }
}
