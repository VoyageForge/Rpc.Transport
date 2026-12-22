using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>会话的当前阶段。无预建实例的端点在握手通过后才创建 Session。</summary>
    public enum RpcSessionState
    {
        Created,
        Connecting,
        Connected,
        Suspended,
        Reconnecting,
        Closing,
        Closed
    }

    // 会话自己维护状态和当前通道。只有本文件负责状态迁移。
    public abstract partial class Session
    {
        private readonly object _gate = new object();
        private RpcSessionState _state = RpcSessionState.Created;
        private RpcChannel _channel;
        private int _retentionMs;
        private long _expiresAt;
        private Timer _expiry;
        private Func<Task> _resumeClient;
        private volatile bool _autoReconnect;
        private bool _peerClosing;
        private Task<bool> _closeTask;
        private object _dialOwner;
        private readonly TaskCompletionSource<string> _closed =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 端点在宿主线程交付挂起和终止事件，先订阅再检查当前状态，避免漏掉立即断线。
        internal event Action Changed;
        /// <summary>永久关闭时完成，结果是关闭原因。</summary>
        public Task<string> Closed => _closed.Task;
        /// <summary>客户端的恢复凭据，请勿记录到日志。</summary>
        public string ReconnectKey { get; private set; }
        /// <summary>上次连接中断的原因。</summary>
        public string LastSuspensionReason { get; private set; }

        /// <summary>逻辑会话的当前阶段。</summary>
        public RpcSessionState State
        {
            get { lock (_gate) return _state; }
        }

        /// <summary>正在等待恢复或已开始恢复握手。</summary>
        public bool IsSuspended
        {
            get { lock (_gate) return _state == RpcSessionState.Suspended || _state == RpcSessionState.Reconnecting; }
        }

        internal RpcChannel Channel
        {
            get
            {
                lock (_gate) return _state == RpcSessionState.Connected && !_channel.Connection.IsClosed ? _channel : null;
            }
        }

        /// <summary>断线后是否自动重连，默认关闭。</summary>
        public bool AutoReconnect
        {
            get => _autoReconnect;
            set
            {
                _autoReconnect = value;
                if (value && State == RpcSessionState.Suspended && _resumeClient != null) Changed?.Invoke();
            }
        }

        // 预建 Session 在首次握手失败后可以重试。同一实例只允许一个拨号端点。
        internal bool TryBeginConnect(object dialOwner)
        {
            lock (_gate)
            {
                if (_state != RpcSessionState.Created) return false;
                _dialOwner = dialOwner;
                _state = RpcSessionState.Connecting;
                return true;
            }
        }

        internal void CancelConnect(object dialOwner)
        {
            lock (_gate)
            {
                // 取消和端点释放都可能排队，旧回调不能撤销下一次拨号。
                if (_state != RpcSessionState.Connecting || _dialOwner != dialOwner) return;
                _dialOwner = null;
                _state = RpcSessionState.Created;
            }
        }

        /// <summary>用原凭据恢复挂起的客户端会话。</summary>
        public Task ReconnectAsync()
        {
            Func<Task> resume;
            lock (_gate)
            {
                if (_state != RpcSessionState.Suspended || _resumeClient == null)
                    throw new InvalidOperationException("只有挂起的客户端会话可以发起恢复。");
                resume = _resumeClient;
            }
            return resume();
        }

        internal bool TryBeginResume()
        {
            lock (_gate)
            {
                if (_state != RpcSessionState.Suspended) return false;
                _state = RpcSessionState.Reconnecting;
                return true;
            }
        }

        // 恢复失败保留原计时器，反复重试不会延长窗口。
        internal void CancelResume()
        {
            lock (_gate)
                if (_state == RpcSessionState.Reconnecting) _state = RpcSessionState.Suspended;
        }

        internal void ValidateAttach(bool resume)
        {
            lock (_gate) CheckAttachState(resume, null);
        }

        private (int Idle, int Timeout) CheckAttachState(bool resume, object dialOwner)
        {
            if (_state == RpcSessionState.Closed || _state == RpcSessionState.Closing)
                throw new ObjectDisposedException(GetType().Name);
            var expected = resume ? RpcSessionState.Reconnecting :
                dialOwner != null ? RpcSessionState.Connecting : RpcSessionState.Created;
            if (_state != expected || _dialOwner != dialOwner)
                throw new InvalidOperationException("会话状态不允许接入该连接。");
            if (resume && Stopwatch.GetTimestamp() >= _expiresAt)
            {
                Terminate("RESUME_EXPIRED");
                throw new InvalidOperationException("会话恢复窗口已结束。");
            }
            Dispatcher.Validate();
            var heartbeat = Heartbeat;
            if (heartbeat.Idle <= 0 || heartbeat.Timeout <= 0)
                throw new InvalidOperationException("心跳配置必须为正数。");
            return heartbeat;
        }

        /// <summary>确认写完后再次校验。装入新通道成功才撤销原恢复期限。</summary>
        internal void Attach(ConnectionBase connection, int retentionMs, bool resume,
            object dialOwner = null, string key = null, Func<Task> resumeClient = null)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            lock (_gate)
            {
                var heartbeat = CheckAttachState(resume, dialOwner);
                var previous = _state;
                var channel = new RpcChannel(connection, this);
                // 自定义传输可能在启动时同步交付首包，允许首包中的反向调用。
                _channel = channel;
                _state = RpcSessionState.Connected;
                try
                {
                    channel.Start(heartbeat.Idle, heartbeat.Timeout);
                    if (connection.IsClosed) throw new IOException("接入期间连接已关闭。");
                }
                catch
                {
                    if (_channel == channel)
                    {
                        _channel = null;
                        _state = previous;
                    }
                    throw;
                }

                _dialOwner = null;
                _retentionMs = retentionMs;
                _expiry?.Dispose();
                _expiry = null;
                ReconnectKey = key;
                _resumeClient = resumeClient;
            }
        }

        /// <summary>临时断开可恢复的会话。</summary>
        public void Suspend()
        {
            ConnectionBase connection;
            lock (_gate)
            {
                if (_state == RpcSessionState.Closed || _state == RpcSessionState.Closing)
                    throw new ObjectDisposedException(GetType().Name);
                if (_retentionMs == 0) throw new InvalidOperationException("当前会话未启用恢复。");
                connection = _channel?.Connection;
            }
            connection?.Close("CONNECTION_LOST");
        }

        internal void Lost(ConnectionBase connection, string reason)
        {
            bool suspend;
            lock (_gate)
            {
                if (_channel?.Connection != connection) return;
                suspend = _state != RpcSessionState.Closing && _retentionMs > 0;
                if (suspend)
                {
                    _channel = null;
                    _state = RpcSessionState.Suspended;
                    // 候选连接在启动时同步关闭，原挂起通知和到期时间仍有效。
                    if (_expiry != null) return;
                    LastSuspensionReason = reason;
                    StartExpiryTimer();
                }
                else if (_state == RpcSessionState.Closing)
                    reason = _peerClosing ? "PEER_CLOSED" : "CONNECTION_CLOSED";
            }

            if (suspend) Changed?.Invoke();
            else Terminate(reason);
        }

        private void StartExpiryTimer()
        {
            Timer timer = null;
            timer = new Timer(_ => Terminate("RESUME_EXPIRED", timer), null,
                Timeout.Infinite, Timeout.Infinite);
            _expiresAt = Stopwatch.GetTimestamp() + (long)(_retentionMs * (Stopwatch.Frequency / 1000.0));
            _expiry = timer;
            timer.Change(_retentionMs, Timeout.Infinite);
        }

        /// <summary>请求双方结束会话。两秒内收到确认返回 true。</summary>
        public Task<bool> CloseAsync()
        {
            lock (_gate)
            {
                if (_closeTask != null) return _closeTask;
                if (_state != RpcSessionState.Connected)
                {
                    Terminate("CONNECTION_CLOSED");
                    return Task.FromResult(false);
                }
                _state = RpcSessionState.Closing;
                return _closeTask = FinishCloseAsync(_channel);
            }
        }

        private async Task<bool> FinishCloseAsync(RpcChannel channel)
        {
            try { return await channel.RequestCloseAsync().ConfigureAwait(false); }
            finally { Terminate("CONNECTION_CLOSED"); }
        }

        internal async Task ReceiveCloseAsync(RpcChannel channel)
        {
            lock (_gate)
            {
                if (_channel != channel) return;
                _state = RpcSessionState.Closing;
                _peerClosing = true;
            }
            try { await channel.ReplyToCloseAsync().ConfigureAwait(false); }
            finally { Terminate("PEER_CLOSED"); }
        }

        public void Dispose()
        {
            // Unity 同步卸载时只给关闭帧一个很短的发包窗口。
            Task<bool> sent = null;
            lock (_gate)
            {
                if (_state == RpcSessionState.Connected)
                {
                    _state = RpcSessionState.Closing;
                    sent = _channel.SendCloseAsync();
                }
            }
            sent?.Wait(100);
            Terminate("CONNECTION_CLOSED");
        }

        internal void Terminate(string reason, Timer expiry = null)
        {
            RpcChannel channel;
            lock (_gate)
            {
                // 已排队的旧定时器不能关闭新连接。
                if (_state == RpcSessionState.Closed || (expiry != null && _expiry != expiry)) return;
                _state = RpcSessionState.Closed;
                _dialOwner = null;
                _resumeClient = null;
                ReconnectKey = null;
                _expiry?.Dispose();
                _expiry = null;
                channel = _channel;
                _channel = null;
                if (_retentionMs > 0) Blackboard.Clear();
                _closed.TrySetResult(reason);
            }

            channel?.Connection.Close(reason);
            Changed?.Invoke();
            Changed = null;
            if (_retentionMs == 0) DeliverUnhostedClose(Monitor.IsEntered(_gate));
        }
    }
}
