using System.Threading;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        /// <summary>一次 TCP 绑定独享的资源，旧请求和心跳始终使用同一条流。</summary>
        internal sealed partial class SessionBinding
        {
            /// <summary>这条绑定所属的逻辑会话，用于入站分发与断线回收。</summary>
            private readonly Session _owner;

            /// <summary>本代次独占的物理连接；重连会创建新的 SessionBinding。</summary>
            private readonly ConnectionBase _transport;

            /// <summary>连接生命周期令牌，断线时取消，用于结束在途读写与心跳。</summary>
            private CancellationToken _connectionToken => _transport.Lifetime;

            /// <summary>空闲多久后发 Ping，来自会话在 Bind 时读取的配置。</summary>
            private readonly int _heartbeatIdle;

            /// <summary>发出 Ping 后等待对端活动的超时，来自会话配置。</summary>
            private readonly int _heartbeatTimeout;

            /// <summary>为一条新连接建立绑定，并订阅断开通知以便回收等待项。</summary>
            /// <param name="owner">所属逻辑会话。</param>
            /// <param name="transport">本代次的物理连接。</param>
            /// <param name="heartbeatIdle">心跳空闲阈值（毫秒）。</param>
            /// <param name="heartbeatTimeout">心跳探测超时（毫秒）。</param>
            internal SessionBinding(Session owner, ConnectionBase transport, int heartbeatIdle, int heartbeatTimeout)
            {
                _heartbeatIdle = heartbeatIdle;
                _heartbeatTimeout = heartbeatTimeout;
                _owner = owner;
                _transport = transport;
                transport.Disconnected += OnDisconnected;
            }

            /// <summary>是否已经启动过接收与心跳；未启动前不允许发送业务帧。</summary>
            internal bool Started { get; private set; }

            /// <summary>判断某个物理连接是否仍属于本代次绑定（重连后旧连接不再拥有会话）。</summary>
            internal bool Owns(ConnectionBase transport) => _transport == transport;

            /// <summary>
            /// 启动本代次的收包与心跳：先把收包时间标记为现在，再启动心跳监测，
            /// 最后安装分发回调。安装回调会触发底层连接开始读循环。
            /// </summary>
            internal void Start()
            {
                Started = true;
                MarkFrameReceived();
                _ = MonitorHeartbeatAsync(_heartbeatIdle, _heartbeatTimeout, _connectionToken);
                _transport.ReceiveWith(packet => DispatchAsync(_transport, packet, this, null, null));
            }

            /// <summary>关闭本代次的物理连接；逻辑会话是否保留由 <see cref="Session.Lost"/> 决定。</summary>
            internal void Close(string reason) => _transport.Close(reason);

            /// <summary>
            /// 物理连接断开回调：先让仍在等待的调用立即失败，
            /// 再通知会话回收本代次（可恢复会话进入挂起，否则永久结束）。
            /// </summary>
            private void OnDisconnected(string reason)
            {
                FailAllPending(reason);
                _owner.Lost(this, reason);
            }
        }
    }
}