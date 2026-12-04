using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Shared;
using System;
using System.Net;
using System.Threading;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Tcp;
using VoyageForge.Rpc.Transport.Unity;
using UnityEngine;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    /// <summary>将双向 Session 示例挂到场景 GameObject 上即可运行，并在 Console 输出双方结果。</summary>
    public sealed class BidirectionalSessionSampleRunner : MonoBehaviour
    {
        private TcpServer server;
        private ClientSession client;
        private CancellationTokenSource timeout;

        /// <summary>创建监听端和连接端，在真实 TCP 会话上运行登录和查询示例。</summary>
        private async void OnEnable()
        {
            var run = timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                server = TcpRpcServerHost.Instance.CreateServer();

                var session = client = new ClientSession();
                server.Error += Debug.LogException;
                var address = server.Start(new IPEndPoint(IPAddress.Loopback, 0));
                var token = timeout.Token;
                await session.ConnectAsync(address, new ClientHello { DeviceId = SystemInfo.deviceUniqueIdentifier }, token);
                token.ThrowIfCancellationRequested();
                foreach (var result in await SampleClient.RunAsync(session, token))
                    Debug.Log("[BidirectionalSessionSample] " + result);
                await session.CloseAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (timeout != run) return;
                OnDisable();
                Debug.LogException(error);
            }
        }

        /// <summary>移除网络端点及回调，释放本轮示例的超时资源。</summary>
        private void OnDisable()
        {
            timeout?.Cancel();
            client?.Dispose();
            server?.Dispose();
            client = null;
            server = null;
            timeout?.Dispose();
            timeout = null;
        }
    }
}