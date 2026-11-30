using System.Threading;

namespace VoyageForge.Rpc.Transport
{
    public abstract partial class Session
    {
        /// <summary>一次 TCP 绑定独享的资源，旧请求和心跳始终使用同一条流。</summary>
        internal sealed partial class SessionBinding
        {
            private readonly Session _owner;

            private readonly ConnectionBase _transport;
            private CancellationToken _connectionToken => _transport.Lifetime;

            private readonly int _heartbeatIdle;
            private readonly int _heartbeatTimeout;

            internal SessionBinding(Session owner, ConnectionBase transport, int heartbeatIdle, int heartbeatTimeout)
            {
                _heartbeatIdle = heartbeatIdle;
                _heartbeatTimeout = heartbeatTimeout;
                _owner = owner;
                _transport = transport;
                transport.Disconnected += OnDisconnected;
            }

            internal bool Started { get; private set; }
            internal bool Owns(ConnectionBase transport) => _transport == transport;

            internal void Start()
            {
                Started = true;
                MarkFrameReceived();
                _ = MonitorHeartbeatAsync(_heartbeatIdle, _heartbeatTimeout, _connectionToken);
                _transport.ReceiveWith(packet => DispatchAsync(_transport, packet, this, null, null));
            }

            internal void Close(string reason) => _transport.Close(reason);

            private void OnDisconnected(string reason)
            {
                FailAllPending(reason);
                _owner.Lost(this, reason);
            }
        }
    }
}