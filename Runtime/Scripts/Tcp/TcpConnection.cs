using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace VoyageForge.Rpc.Transport.Tcp
{
    /// <summary>持有一个 TCP socket。负责拆帧、串行写帧和断开通知，每次重连都创建新的实例。</summary>
    public sealed class TcpConnection : ConnectionBase
    {
        /// <summary>底层套接字；关闭时由 CloseTransport 释放。</summary>
        private readonly TcpClient client;

        /// <summary>套接字对应的网络流；拨号完成后才创建，收包与写包都依赖它。</summary>
        private NetworkStream stream;

        /// <summary>当前分帧器；握手阶段限制较严，会话绑定后会切换到业务帧上限。</summary>
        private TcpFrameProtocol protocol;

        /// <summary>写锁：保证多条并发调用不会交错写入半帧。</summary>
        private readonly SemaphoreSlim writer = new SemaphoreSlim(1, 1);

        /// <summary>接管一个已经连接的 socket。注册回调后调用 StartReceiving 开始收包。</summary>
        public TcpConnection(TcpClient client, int maxFrameBytes = 1024 * 1024)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            protocol = new TcpFrameProtocol(maxFrameBytes);
            stream = client.GetStream();
            client.NoDelay = true;
        }

        /// <summary>端点在拨号前取得连接所有权，因此组件在握手期间退出也能立即关闭 socket。</summary>
        internal TcpConnection(AddressFamily family, TcpFrameProtocol handshakeProtocol)
        {
            client = new TcpClient(family);
            protocol = handshakeProtocol;
        }

        /// <summary>主动拨号到服务端并完成流初始化；成功后即可发送握手帧。</summary>
        /// <param name="address">服务端地址。</param>
        internal async Task ConnectAsync(IPEndPoint address)
        {
            await client.ConnectAsync(address.Address, address.Port).ConfigureAwait(false);
            stream = client.GetStream();
            client.NoDelay = true;
        }

        // 握手完成且读循环暂停后，切换到该会话配置的业务帧长度上限。
        internal void SetFrameProtocol(TcpFrameProtocol sessionProtocol) => protocol = sessionProtocol;

        /// <summary>每条连接启动一次读循环，每次回调交付一个完整包。</summary>
        protected override void StartReceiveCore() => _ = Task.Run(ReadLoopAsync);

        /// <summary>
        /// 读循环：按顺序读帧并交给消费者，直到对端正常关闭或发生任何异常。
        /// 无论退出原因如何，最后都会关闭连接，让等待中的调用与心跳结束。
        /// </summary>
        private async Task ReadLoopAsync()
        {
            try
            {
                while (!Lifetime.IsCancellationRequested)
                {
                    var packet = await protocol.ReadPacketAsync(stream, Lifetime).ConfigureAwait(false);
                    if (packet == null) break;
                    await DeliverPacketAsync(packet).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 半帧、读取错误或收包回调异常都会终止本条连接。
            }
            finally
            {
                Close("CONNECTION_LOST");
            }
        }

        /// <summary>串行写包。取消等待不会截断另一条正在写入的消息。</summary>
        public override async Task SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
        {
            Lifetime.ThrowIfCancellationRequested();
            await writer.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                Lifetime.ThrowIfCancellationRequested();
                await protocol.WritePacketAsync(stream, packet, Lifetime).ConfigureAwait(false);
            }
            catch (IOException)
            {
                Close("CONNECTION_LOST");
                throw;
            }
            finally
            {
                writer.Release();
            }
        }

        /// <summary>关闭 socket，使进行中的读写立即退出。</summary>
        protected override void CloseTransport() => client.Close();
    }
}
