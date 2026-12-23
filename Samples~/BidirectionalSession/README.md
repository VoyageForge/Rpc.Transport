# 双向会话

从 [BidirectionalSessionSample.cs](BidirectionalSessionSample.cs) 开始。服务端和客户端都在本机运行，登录过程中服务端会主动调用客户端。

```csharp
using var server = SampleServer.Start(0);
using var client = await SampleClient.ConnectAsync(server.LocalEndpoint.Port);
await client.Account.LoginAsync("demo", "sample", ct);
string welcome = client.Welcome;
string profile = await client.Account.GetProfileAsync(ct);
```

端口 `0` 表示让系统选一个空闲端口。也可以两端都填 `9000`。示例中的 `ct` 是调用方的 CancellationToken。

## 在 Unity 中试一次

Unity Package Manager → VoyageForge RPC Transport → Samples → 导入「双向 Session 基础示例」。打开 `Scenes/BidirectionalRpcDemo.unity`，进入 Play Mode。

1. 点击「连接」，在本机临时端口建立 TCP 会话。客户端在 SessionOpen 中发送设备标识，服务端通过 SessionReady 返回名称，两端的 OnSessionCreated 都在 Connected 前运行。
2. 使用预填的账号 `demo`、密码 `sample` 点击「登录」。右侧显示服务端黑板中的用户，左侧显示客户端收到的欢迎回调。
3. 点击「查询用户」读取服务端资料。也可以在登录前查询，观察服务端返回的「请先登录」错误。
4. 登录后点击「模拟断线」，待恢复后再次查询，检查服务端仍返回原用户。
5. 点击「断开」释放双方 Session。重新连接后可从空的会话状态再操作一次。

如果只想看控制台结果，可以在任意场景挂载 `BidirectionalSessionSampleRunner`。面板和自动运行组件都使用同一对连接入口，无需手动配置网络管理器。

## 在 .NET 10 中试一次

把 Rpc.Executor 和 Rpc.Transport 并列检出后，在 Rpc.Transport 目录执行 `dotnet run --project DotNet~/BidirectionalSession`。Unity 和控制台共用同一份接口、Controller 和握手代码。

```text
欢迎 demo
当前用户：demo
```

## 沿着一次登录阅读

1. [SampleServer.Start](Server/SampleServer.cs) 注册 `ServerSession` 并开始监听。[SampleClient.ConnectAsync](Client/SampleClient.cs) 发送设备标识，返回的 `ClientSession` 已经收到服务端名称并启用自动恢复。
2. [AccountController](Server/AccountController.cs) 校验示例账号，把用户名写入服务端会话的 Blackboard，再通过同一条连接调用客户端的 `WelcomeAsync`。
3. [NotificationController](Client/NotificationController.cs) 把欢迎消息写入客户端会话。登录请求完成后，`client.Welcome` 读取本地消息，`client.Account.GetProfileAsync(ct)` 则查询服务端。
4. [RpcDemoPanel](UI/RpcDemoPanel.cs) 只持有一个服务端和一个客户端会话。点击「模拟断线」后，双方校验介绍并接回原有会话，保留登录状态。

如果应用已经持有连接好的 TCP Socket，可单独阅读 [DirectAttach](DirectAttach/README.md)。这部分沿用了原 Executor 的网络示例。

## 两个客户端持有同一重连凭据

活跃会话已有连接时，重复恢复会收到 `ResumeBusy`，现有连接可以继续调用。挂起期间，服务端先处理并通过校验的恢复请求取得占位，后续请求即使持有相同凭据也会收到 `ResumeBusy`。确认写入失败会释放占位，其余客户端可在原恢复期限内重新申请。

凭据代表恢复资格。若凭据泄露，先获准接入的一方也可能是凭据副本的持有者；当前协议只保证同一时刻有一条连接。服务端永久释放会话后，旧凭据会收到 `ResumeRejected`。
