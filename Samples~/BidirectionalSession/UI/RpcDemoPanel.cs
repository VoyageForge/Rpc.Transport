using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport.Tcp;
using UnityEngine;
using UnityEngine.UIElements;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Client;
using VoyageForge.Rpc.Transport.Samples.BidirectionalSession.Server;

namespace VoyageForge.Rpc.Transport.Samples.BidirectionalSession
{
    [RequireComponent(typeof(UIDocument))]
    public sealed class RpcDemoPanel : MonoBehaviour
    {
        private VisualElement root;
        private ClientSession client;
        private TcpServer server;
        private CancellationTokenSource request;
        private readonly Queue<string> entries = new Queue<string>();

        /// <summary>绑定界面按钮。</summary>
        private void OnEnable()
        {
            root = GetComponent<UIDocument>().rootVisualElement;
            entries.Clear();
            root.Q<Button>("connect").clicked += Connect;
            root.Q<Button>("disconnect").clicked += Disconnect;
            root.Q<Button>("interrupt").clicked += Interrupt;
            root.Q<Button>("login").clicked += Login;
            root.Q<Button>("profile").clicked += Profile;
            RefreshControls();
        }

        /// <summary>解除按钮订阅并释放连接，避免关闭后的回调访问旧界面。</summary>
        private void OnDisable()
        {
            root.Q<Button>("connect").clicked -= Connect;
            root.Q<Button>("disconnect").clicked -= Disconnect;
            root.Q<Button>("interrupt").clicked -= Interrupt;
            root.Q<Button>("login").clicked -= Login;
            root.Q<Button>("profile").clicked -= Profile;
            ReleaseSessions();
        }

        private void Connect() => Run(async ct =>
        {
            server = SampleServer.Start(0);
            RefreshControls();
            Set("endpoint", server.LocalEndpoint + " · TCP");
            var connected = await SampleClient.ConnectAsync(server.LocalEndpoint.Port,
                SystemInfo.deviceUniqueIdentifier, ct);
            if (ct.IsCancellationRequested)
            {
                connected.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            client = connected;
            client.Suspended += OnSuspended;
            client.Resumed += OnResumed;
            client.Terminated += OnTerminated;
            Log("已连接到" + client.Name);
        });

        private void Login() => Run(async ct =>
        {
            string user = root.Q<TextField>("user").value;
            string password = root.Q<TextField>("password").value;
            await client.Account.LoginAsync(user, password, ct);
            ct.ThrowIfCancellationRequested();
            Set("notice", client.Welcome);
            Set("identity", (string)server.Sessions[0].Blackboard["User"]);
            Log("服务端已回调 WelcomeAsync，登录成功");
        });

        private void Profile() => Run(async ct =>
        {
            var user = await client.Account.GetProfileAsync(ct);
            ct.ThrowIfCancellationRequested();
            Set("result", user);
            Log("服务端返回用户 " + user);
        });

        private void Interrupt() => client?.Suspend();

        private void OnSuspended()
        {
            Log("连接中断，正在恢复原会话");
            RefreshControls();
        }

        private void OnResumed()
        {
            Log("已恢复原会话，可直接查询断线前的用户");
            RefreshControls();
        }

        private void OnTerminated(string reason)
        {
            Disconnect();
            Log(reason);
        }

        // 每次操作独占一个取消源。断开后旧请求的回调不能改动下一轮连接的界面。
        private async void Run(Func<CancellationToken, Task> action)
        {
            if (request != null) return;
            using var run = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            request = run;
            RefreshControls();
            try { await action(run.Token); }
            catch (Exception error)
            {
                if (request != run) return;
                if (client == null) Disconnect();
                Log(error is OperationCanceledException ? "请求超时" : error.Message);
            }
            finally
            {
                if (request == run)
                {
                    request = null;
                    RefreshControls();
                }
            }
        }

        /// <summary>关闭本次连接并清空与旧 Session 相关的界面状态。</summary>
        private void Disconnect()
        {
            ReleaseSessions();
            Set("endpoint", "本机 TCP · 等待连接");
            Set("identity", "—");
            Set("result", "—");
            Set("notice", "尚未收到欢迎消息");
            Log("本次会话已关闭");
            RefreshControls();
        }

        /// <summary>释放两端及其待派发回调，清理当前请求资源。</summary>
        private void ReleaseSessions()
        {
            var pending = request;
            request = null;
            pending?.Cancel();
            if (client != null)
            {
                client.Suspended -= OnSuspended;
                client.Resumed -= OnResumed;
                client.Terminated -= OnTerminated;
                client.Dispose();
                client = null;
            }
            server?.Dispose();
            server = null;
        }

        /// <summary>按连接状态和请求状态设置按钮可用性。</summary>
        private void RefreshControls()
        {
            bool busy = request != null;
            bool connected = client?.IsConnected == true;
            Set("status", client?.IsSuspended == true ? "重连中" : busy ? "处理中" : connected ? "已连接" : "未连接");
            root.Q<Button>("connect").SetEnabled(server == null && !busy);
            root.Q<Button>("disconnect").SetEnabled(server != null);
            foreach (var name in new[] { "login", "profile", "interrupt" })
                root.Q<Button>(name).SetEnabled(!busy && connected);
        }

        /// <summary>更新指定名称的界面标签。</summary>
        private void Set(string name, string value) => root.Q<Label>(name).text = value;

        /// <summary>保留最近十条调用记录。</summary>
        private void Log(string entry)
        {
            if (entries.Count == 10) entries.Dequeue();
            entries.Enqueue(entry);
            Set("log", string.Join("\n", entries));
        }
    }
}