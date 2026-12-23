# 进阶示例 · 接管已有 TCP 连接

原 Rpc.Executor 的 Session 示例现在随 Transport 的「双向 Session 基础示例」导入。常规登录、回调和重连可直接运行[上一级示例](../README.md)。

如果接入逻辑已在应用中完成，两端分别将自己持有的已连接 `TcpClient` 交给 [SessionSample.CreateSession](SessionSample.cs)。会话接管套接字，释放会话时也会关闭连接。直接接管会跳过 SessionOpen、Hello 和恢复握手。

```csharp
using var session = SessionSample.CreateSession(connectedClient);
await SessionSample.LoginAsync(session, "demo", "sample", ct);
var user = await session.Remote<ISessionApi>().WhoAmIAsync();
```

[GameSession](Caller/GameSession.cs) 声明远端 API 和本地 Controller。[SessionController](Receiver/SessionController.cs) 读取当前 Session 的示例校验委托并写入用户。委托只检查参数是否为空，仅供演示。完整的本机连接过程见[直接接管测试](../Tests/DirectAttachTests.cs)。

如果之前已导入 Executor 的 Session 示例，先备份本地修改并移除旧副本，避免同一份脚本在 Assets 中出现两次。
