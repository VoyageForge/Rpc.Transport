using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport
{
    /// <summary>监测一条物理连接上的收包活动，超时时只关闭这条连接。</summary>
    internal sealed class SessionHeartbeat
    {
        private readonly ConnectionBase _transport;

        internal SessionHeartbeat(ConnectionBase transport) => _transport = transport;

        /// <summary>连接建立或最近一次收到完整帧时的单调时钟时间戳，供心跳监视器计算空闲时长。</summary>
        private long _lastReceiveTimestamp;

        /// <summary>用当前单调时钟值原子更新收包时间，供心跳监视器跨线程读取。</summary>
        internal void MarkFrameReceived() =>
            Interlocked.Exchange(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());

        /// <summary>每条连接最多有一个未决探测。收到业务帧或心跳帧都说明对端仍在发送数据。</summary>
        /// <param name="idle">空闲多少毫秒后开始探测。</param>
        /// <param name="timeout">发出 Ping 后等待对端活动的毫秒数。</param>
        /// <param name="ct">连接生命周期令牌，断线或释放时结束监测。</param>
        internal async Task MonitorHeartbeatAsync(int idle, int timeout, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // 用单调时钟计算空闲时长，不受系统时间调整影响。
                    long last = Interlocked.Read(ref _lastReceiveTimestamp);
                    double elapsed = (Stopwatch.GetTimestamp() - last) * 1000.0 / Stopwatch.Frequency;
                    if (elapsed < idle)
                    {
                        await Task.Delay((int)Math.Ceiling(idle - elapsed), ct).ConfigureAwait(false);
                        continue;
                    }

                    // 在排队写 Ping 前启动截止计时，避免堵塞的写操作使探测永久悬挂。
                    var deadline = Task.Delay(timeout, ct);
                    var send = SendHeartbeatAsync(_transport, CmdOp.Ping, ct);
                    if (await Task.WhenAny(send, deadline).ConfigureAwait(false) == deadline && !send.IsCompleted)
                        _transport.Close("HEARTBEAT_TIMEOUT");

                    await send.ConfigureAwait(false);
                    await deadline.ConfigureAwait(false);

                    // 探测窗口内收包时间没有推进，说明对端不再发送任何完整帧。
                    if (Interlocked.Read(ref _lastReceiveTimestamp) == last)
                    {
                        _transport.Close("HEARTBEAT_TIMEOUT");
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
            }
            catch (System.IO.IOException)
            {
                _transport.Close("CONNECTION_LOST");
            }
            catch (System.Net.Sockets.SocketException)
            {
                _transport.Close("CONNECTION_LOST");
            }
        }

        /// <summary>
        /// 发送一个空正文的心跳帧（Ping/Pong）。
        /// 心跳不需要前缀，正文为空；失败由调用方决定是否关闭连接。
        /// </summary>
        /// <param name="connection">本代次的物理连接。</param>
        /// <param name="op">Ping 或 Pong。</param>
        /// <param name="ct">写锁等待使用的取消令牌。</param>
        internal static Task SendHeartbeatAsync(ConnectionBase connection, CmdOp op, CancellationToken ct = default) =>
            connection.SendAsync(op, Array.Empty<byte>(), ct);
    }
}
