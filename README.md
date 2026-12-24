# VoyageForge RPC Transport

在 Unity 2022.3 或 .NET 10 中通过 TCP 调用远端方法。先在同一个进程里跑一次 Echo。

```csharp
using var server = EchoServer.Start(9000);
using var client = await EchoClient.ConnectAsync(9000);
var result = await client.EchoAsync("Hello World");
```

## 运行示例

- **Unity** 在已配置 [MemoryPack](#memorypack-依赖) 的项目中，依次导入 Executor 和 Transport。在 Package Manager 的 Transport 样例中导入「三行跑通 Echo」，打开任意场景点击 Play。Console 会输出 `RPC Echo → Hello World`。示例只在编辑器播放时自动执行一次，结束后释放端口。移除导入的 Echo 样例即可关闭自动执行。
- **.NET 10** 将 `Rpc.Executor` 和 `Rpc.Transport` 两个仓库放在同级目录。在 `Rpc.Transport` 下运行 `dotnet run --project DotNet~/Echo`，终端会输出 `Hello World`。如需换端口，可在命令末尾加 `-- 9001`。

两个环境共用 [Echo.cs](Samples~/Echo/Echo.cs)。示例自动选择空闲端口，方便同时运行多个实例。上面的三行代码演示显式使用 9000 端口。默认仅监听本机 `127.0.0.1`。握手成功后 `ConnectAsync` 才返回，下一行可以直接发出请求。服务端可传 `0` 让系统选端口，客户端改用 `server.LocalEndpoint.Port` 连接。

## 换成自己的业务

在业务程序集里声明接口和实现，引用 `VoyageForge.Rpc.Transport` 和 `VoyageForge.Rpc.Executor`。Unity 启动时，包内的 `VoyageForge.Rpc.Transport.Unity` 会自动注册主线程派发器。只使用 `TcpRpcClient` 的项目无需在场景里挂载组件，也无需为派发器配置 `link.xml`。

```csharp
using System.Threading.Tasks;
using VoyageForge.Rpc.Transport;

[RpcInterface]
public partial interface IEchoApi
{
    Task<string> EchoAsync(string message);
}

public sealed partial class EchoController : RpcControllerBase, IEchoApi
{
    public Task<string> EchoAsync(string message) => Task.FromResult(message);
}
```

生成器根据 `IEchoApi` 生成 `EchoClient`，根据 `EchoController` 生成 `EchoServer`。客户端本身是一个 Session。握手路由名取自契约，默认是 `Echo`。服务端只注册此 Controller。要在 Unity 主线程访问场景对象，可继承 `MainThreadRpcControllerBase`。

单接口和无参构造的 Controller 可使用以上约定。多接口、自定义工厂或双向调用见[双向 Session 示例](Samples~/BidirectionalSession/README.md)。[生成规则](CodeGen~/README.md) · [会话架构](Documentation/SessionArchitecture.md)

## 在自己的项目引用 Git 仓库

Unity 可从 Package Manager 的 Git URL 入口依次安装 `https://github.com/VoyageForge/Rpc.Executor.git` 和 `https://github.com/VoyageForge/Rpc.Transport.git`，用 `#` 指定包含上述功能的提交。两个包也可从本地 `package.json` 安装。

.NET 10 项目可用 Git 子模块或普通检出，将两个仓库分别放入项目的 `deps/Rpc.Executor` 和 `deps/Rpc.Transport`。在应用的 SDK 风格 `.csproj` 的 `<Project>` 内加入这一行，再把自己的接口和 Controller 放入项目即可。

```xml
<Import Project="deps/Rpc.Transport/DotNet~/VoyageForge.Rpc.Transport.targets" />
```

导入文件会引用两个运行时工程、MemoryPack 和随包提供的生成器，并排除仓库里的 Unity 脚本。首次还原需要能获取 MemoryPack 1.22.0。只需要本地执行器的项目可以直接引用 `Rpc.Executor/DotNet~/VoyageForge.Rpc.Executor.csproj`。

## 自定义 Session 的连接与关闭

TCP 通讯使用 v6 帧协议，部署时请同时更新两端。业务可以直接创建本地 Session，服务端仍按握手中的 Kind 选择工厂。客户端在 Unity 主线程发起首次连接。

```csharp
// 客户端 Session 类型中声明服务端注册的 Kind：
public override string SessionKind => "game";
```

```csharp
using VoyageForge.Rpc.Transport.Tcp;

using var session = new ClientSession();
await session.ConnectAsync(endpoint, new ClientHello { DeviceId = deviceId }, ct);
await session.Remote<IAccountApi>().LoginAsync(userName, password, ct);
bool confirmed = await session.CloseAsync();
```

没有业务介绍的会话可调用 `session.ConnectAsync(ip, port, ct)`。连接任务在收到 SessionReady 并绑定成功后完成。自动重连默认关闭。恢复窗口内，业务在意外断线后可以调用 `await session.ReconnectAsync()`，沿用黑板、凭据和 CallId。希望自动恢复时，在连接前设置 `session.AutoReconnect = true`。可订阅 `session.Suspended` 显示重连按钮，并在 `session.Resumed` 后恢复操作。手动恢复只发起一次尝试，已有握手在途时会返回错误。

双方均可调用 `CloseAsync()` 永久关闭会话。返回 true 表示收到对端关闭确认；连接已断开或两秒内没有确认时返回 false，本地仍会释放。挂起时没有物理连接，另一端会在保留窗口到期后清理。`Dispose()` 用于同步卸载，尽力发送通知并立即回收资源。

## Session 生命周期

通常用 `session.IsConnected` 判断能否发起远程调用。调试时可直接读取 `session.State`（`RpcSessionState`）。断线时 `Suspended` 表示等待恢复，`Reconnecting` 表示正在尝试接回原会话，两者的 `IsSuspended` 都为真。直到 `Closed` 才永久结束。[状态图与对象职责](Documentation/SessionArchitecture.md)

派生 Session 可以覆写下表的 protected virtual 函数。界面或连接管理器可以订阅对应的实例事件。每个阶段先调用覆写函数，再调用该阶段的事件订阅者。覆写函数无需调用 base 来触发事件。

| 时机 | 派生类回调 | 外部事件 |
|---|---|---|
| 首次连接已绑定，可发起双向 RPC | `OnConnected()` | `Connected` |
| 活动连接断开，逻辑会话进入恢复窗口 | `OnSuspended()` | `Suspended` |
| 客户端发起一次原会话恢复握手 | `OnReconnecting()` | `Reconnecting` |
| 本次恢复握手失败 | `OnReconnectFailed(Exception error)` | `ReconnectFailed` |
| 原实例成功接管新连接 | `OnResumed()` | `Resumed` |
| 会话永久结束，只交付一次 | `OnClosed(string reason)` | `Terminated` |

首次握手中，`Session<THello>.OnSessionCreated(hello)` 可以读取对端介绍。这时连接尚未绑定，需要反向调用时等到 `OnConnected`。恢复时先用 `AcceptResumeHello(hello)` 校验介绍，接入成功后交付 `OnResumed`。

一次掉线只交付一次 `Suspended`，可在回调里读取 `LastSuspensionReason`。自动重试的每次握手分别触发 `Reconnecting`。例如收到 ResumeBusy 后触发 `ReconnectFailed`，仍可在恢复窗口内再试；凭据被拒时，随后交付 `OnClosed("RESUME_REJECTED")`。主动关闭已连接会话直接进入永久结束。首次拨号失败由 `ConnectAsync` 或端点失败回调报告。

Unity 托管端点在宿主线程交付通知，独立端点在交付事件或停止端点的线程执行回调。直接 `Attach` 在调用线程通知就绪；没有端点的会话关闭时使用构造时捕获的同步上下文，无上下文时应使用线程安全的清理逻辑。`await session.Closed` 可独立等待逻辑终态及原因，宿主可能稍后才交付终止回调。可恢复会话的 Blackboard 在逻辑终态时清空，需要在 `OnClosed` 释放的业务资源应由 Session 字段持有。

## 从 0.7.0 升级到 0.8.0

先将 Rpc.Executor 升级到 `0.7.0`，再将 Rpc.Transport 升级到 `0.8.0`。TCP 帧格式沿用 v6。

如果代码直接引用了已移除的 `RpcPeer<TSession>`，服务端改用 `RpcServer`，客户端改用 `VoyageForge.Rpc.Transport.Clients.RpcClient<TSession>`。只需要释放端点时可用 `IDisposable`。场景宿主的 `Track` 只接收 `RpcServer`。

## 从 0.5.0 升级到 0.6.0

三个 UPM 包统一使用 0.6.0。TCP 帧协议升至 v5，部署时同步更新监听端和拨号端。已导入到 Assets 的旧示例副本也需要迁移或重新导入。

| 0.5.0 用法 | 0.6.0 用法 |
|---|---|
| 服务端组件继承 `RpcNetworkManager` | 改为继承 `TcpRpcServerHost`，在 `ConfigureSessions` 注册会话。场景中直接引用旧组件的对象需要重新挂载。 |
| 通过管理器 `CreateClient(...)` 或直接构造 `Tcp.RpcClient<T>` | 用 `new TcpRpcClient<T>(kind)` 创建独立客户端。调用者若需在自身禁用时立即断开，应在 `OnDisable` 中释放客户端。 |
| `MySession.Create()` 或 `MySession.Create(socket)` | 使用 `new MySession()`。手动接管已有连接时，再调用 `session.Attach(socket)`。 |

## 按顺序体验三个示例

| 示例 | 先运行 | 再观察 |
|---|---|---|
| [Echo](Samples~/Echo/Echo.cs) | 导入后点击 Play，或执行 `dotnet run --project DotNet~/Echo` | 从端口到第一次方法调用 |
| [双向会话](Samples~/BidirectionalSession/README.md) | 打开 `BidirectionalRpcDemo.unity`，或执行 `dotnet run --project DotNet~/BidirectionalSession` | 自定义握手、服务端回调、模拟断线后查询用户 |
| [多客户端聊天室](Samples~/ChatRoom/README.md) | 打开 `ChatRoom.unity`，或在 Unity 主线程调用 `await ChatRoomSample.RunAsync()` | 多个会话共用房间目录，同房间消息推送 |

原 Executor 的网络示例随双向会话一起导入，见 [DirectAttach](Samples~/BidirectionalSession/DirectAttach/README.md)。如已导入旧副本，请先备份自己的改动，再移除旧副本。

## Session 与 Controller

| 调用 | 执行位置 |
|---|---|
| `session.Local<UserController>()` | 本端。用注册工厂取得 Controller，RPC Controller 可访问当前逻辑会话。 |
| `session.Remote<IAccountApi>()` | 对端。调用代理的方法时发送请求。 |

Session 用 `[RpcApi]` 声明出站契约，用 `[RpcControllerBinding]` 选择入站 Controller。托管客户端向端点传入 `() => new ClientSession()` 工厂，端点在握手完成时绑定连接。MethodId v3 由协议名、方法名、有序业务参数类型和方法声明的完整返回类型计算。例如，`Task<string>` 使用规范名 `global::System.Threading.Tasks.Task<string>`，无结果的 `Task` 使用 `global::System.Threading.Tasks.Task`。升级后应同时重新编译并部署两端，旧版生成的 MethodId 无法命中新路由。每次调用的取消令牌可通过取消帧通知对端。

登录状态由业务代码写入当前 Session 的 `Blackboard`，后续 Controller 从同一连接读取。字典支持并发访问，字典中对象的线程安全由业务代码负责。

从登录示例跟踪 Controller 工厂注册、MethodId 分发、MemoryPack 参数解码和响应匹配，见[从收到登录请求到执行 AccountController](Documentation/README.md#从收到登录请求到执行-accountcontroller)。

RPC 生成器及构建脚本随 Transport 包发布。[生成代码与构建入口](CodeGen~/README.md) · [Session 与 Connection 的职责](Documentation/SessionArchitecture.md)

## MemoryPack 依赖

Unity 需要 `MemoryPack.Core.dll` 和标有 `RoslynAnalyzer` 的 `MemoryPack.Generator.dll`。请使用与项目中 Roslyn 兼容的分析器，避免重复导入。开启 `overrideReferences` 的 asmdef 需要在 `precompiledReferences` 中列出该 DLL，Transport 的 EditMode 测试程序集使用这种配置。使用默认预编译引用的程序集可直接访问它。

## Unity 场景中的 TCP 生命周期

需要自行管理场景服务端时，在场景根对象上挂载管理器。每次创建服务端时调用一次 `ConfigureSessions`。工厂表属于当前服务端，Kind 区分大小写。重复注册会抛出异常，首次接入时请求未知 Kind 会被拒绝。

```csharp
public sealed class GameServerHost : TcpRpcServerHost
{
    protected override void ConfigureSessions(RpcServer server)
    {
        server.RegisterSession<ServerSession, ServerHello>("game", new ServerHello { Name = "中控" });
    }
}
```

通过管理器创建端点，在 Unity 主线程启动：

```csharp
var server = TcpRpcServerHost.Instance.CreateServer();

server.Connected += session => Debug.Log("收到客户端连接");
var address = server.Start(new IPEndPoint(IPAddress.Loopback, 0));

var client = new TcpRpcClient<ClientSession>("game");
client.Error += error => Debug.LogException(error);
client.Disconnected += (session, reason) => Debug.Log(reason);
client.Start(address, new ClientHello { DeviceId = deviceId }, session =>
    client.OnResult(session.Remote<IAccountApi>().GetProfileAsync(ct),
        profile => Debug.Log(profile), error => Debug.LogException(error)));
```

服务端组件禁用时释放它创建的监听端点。客户端在 Unity 主线程直接构造，随播放或重载由共享的 `RpcUnityDispatcher` 释放，应用也可以提前调用 `Dispose()`。独立客户端无需场景中的服务端组件。`Stop()` 结束本次运行，允许再次启动。在纯 .NET 宿主中由调用者驱动 `Poll()` 并负责释放。

### 调整握手超时

`TcpRpcClient<T>` 和 `TcpServer` 的 `HandshakeTimeoutMilliseconds` 默认是 15000 毫秒，可在 `Start` 前设置，例如 `client.HandshakeTimeoutMilliseconds = 30000;`。场景服务端也可以直接在 `TcpRpcServerHost` 的 Inspector 中设置 **Handshake Timeout Milliseconds**。开始等待后再修改，只影响后续等待。断线后的恢复窗口由 `retentionMilliseconds` 单独控制。

### 首次握手读取对端介绍

`Session<THello>` 声明接收类型。业务 DTO 继承 `Hello` 并标记 `[MemoryPackable]`。例如，服务端的 `ServerSession : Session<ClientHello>` 在 `OnSessionCreated(ClientHello payload)` 中保存设备编号。此钩子运行在连接接入之前，发送反向 RPC 请等到 `Connected`。

继承非泛型 `Session` 的双方可使用 `server.RegisterSession<MySession>("game")` 与 `client.Start(address)` 完成基本握手。


客户端的 `ClientSession : Session<ServerHello>` 会收到中控的介绍。自动恢复原实例时调用 `AcceptResumeHello`，可覆写它检查设备编号。恢复资格由服务端签发的凭据决定。直接 `Session.Attach` 用于已自行完成接入的连接，跳过上述握手钩子。[双向握手示例](Samples~/BidirectionalSession/Server/SampleServer.cs)

### 指定入站 RPC 的执行线程

| 接收端标记 | Controller 方法在哪里启动 |
|---|---|
| 继承 `MainThreadRpcControllerBase` | 全部 RPC 方法进入 Unity 主线程队列，适用于该类实现的所有 RPC 接口。 |
| 接口方法上的 `[RpcMethod(RunOnMainThread = true)]` | 仅此方法进入主线程队列。 |
| 两处均未启用 | 直接在接收线程启动。 |

生成器在编译期确定策略。TCP 收齐请求后按 MethodId 找到强类型分发函数，在后台用 MemoryPack 解码参数。标记的方法将解码后的参数随调用一起入队，由管理器的 `Update` 创建 Controller 并启动调用。Inspector 的 **Max Dispatch Per Frame** 指定每帧最多交付多少项，默认 32，连接事件与 RPC 共用此预算。队列已有 1024 项时，新入队的业务请求收到执行失败响应。

需要主线程路由的 Session 通过管理器创建端点。该标记只作用于入站网络请求。`session.Local<T>()` 在调用者所在线程直接执行。异步方法使用 `ConfigureAwait(false)` 后，其后续代码可能运行在线程池。

## 单条 TCP 连接

连接持有者通过 `ConnectionBase` 收发完整字节包。`TcpConnection` 接管已连接的 socket，负责拆包、串行写入和释放。接收事件只携带包，断开事件只携带原因，每条连接只通知一次。回调在接收或关闭线程执行，Unity 托管端点的业务事件由管理器的队列派发。

```csharp
using var connection = new TcpConnection(connectedSocket);
connection.PacketReceived += packet => HandlePacket(packet);
connection.Disconnected += reason => RecordDisconnect(reason);
connection.StartReceiving();
await connection.SendAsync(packetToSend);
```

每次重连都创建新的 `TcpConnection`。同一个逻辑 Session 可绑定多代连接，每次接入都由新的 `RpcChannel` 管理在途调用和心跳，挂起时 `Session.Connection` 返回 `null`。[物理连接实现](Runtime/Scripts/Tcp/TcpConnection.cs)

## 断线恢复

`server.Sessions` 包含已交付和恢复窗口内的会话。首次握手按 Kind 调用工厂并签发凭据；恢复时校验凭据与类型，接回原会话并跳过工厂调用。

- `Connected` 交付新会话。意外断线或心跳超时时触发 `Suspended`，在途调用结束，挂起期间的新调用返回连接错误。业务请求不会自动重发。
- 启用 AutoReconnect 后，主动连接端尝试恢复，失败后从 250 毫秒退避到最多 4 秒。握手成功后触发 `Resumed`。每次接入都使用独立的流、心跳、请求取消源和写锁。
- 默认保留 30 秒，可通过 `retentionMilliseconds` 配置。失效凭据返回 `RESUME_REJECTED`；挂起超时返回 `RESUME_EXPIRED`。永久结束由 `Closed` 和 `Disconnected` 报告。端点交付关闭事件时移除记录。释放端点会立即清理握手中的套接字、挂起会话、定时器和重试。
- `Session.Suspend()` 可用于演练临时断线。`Dispose()` 永久释放本端；在线对端收到 SessionClose 后永久释放，未收到通知时按恢复窗口回收。示例面板可依次点击「登录」「模拟断线」「查询用户」验证状态保留。

自动恢复的触发、退避、凭据拒绝和停止清理集中在 [RpcClient 的重连逻辑](Runtime/Scripts/Session/RpcClient.Reconnect.cs)。开启自动重连时，首次挂起立即尝试；手动恢复会取消旧的延迟任务。

### 从哪里读代码

- **客户端**：`Start(ip, port, key)` 在 TCP 连上后发送 SessionOpen。空 key 申请新会话；传入此前的 `session.ReconnectKey` 可接回服务端会话。自动重连沿用原客户端对象；换一个客户端端点时会创建新的本地对象。[客户端代码](Runtime/Scripts/Session/RpcClient.cs)
- **收帧**：TCP 读循环始终交付完整包。握手阶段由 SessionHandshake 接收 SessionOpen、应答和心跳；确认并激活后，同一连接的接收回调切换到业务分发。[握手](Runtime/Scripts/Session/SessionHandshake.cs) · [业务分发](Runtime/Scripts/Session/RpcChannel.cs)
- **服务端**：SessionOpen 分支选中 `HandleSessionOpen`，在宿主线程创建或恢复会话并回复 SessionReady。客户端收到确认后才交付可用的 Session。[服务端代码](Runtime/Scripts/Session/RpcServer.cs)
- **socket 释放**：端点在 `WaitForSocket` 中跟踪连接或握手中的 socket，超时、失败或端点退出时负责关闭。绑定后由 TcpConnection 串行读写，关闭时由 RpcChannel 清理本连接的请求并通知 Session。服务端握手确认期间，端点还保留未交付的新 Session，确认失败时一并释放。[端点事件与释放](Runtime/Scripts/Session/RpcEventQueue.cs)
- **请求编号**：`Session.InvokeAsync` 通过 RpcDispatcher 给出站请求分配 CallId。发出请求的 RpcChannel 负责等待它的响应。断线恢复后 Session 继续编号，旧连接的等待项随断线结束。[Session](Runtime/Scripts/Session/Session.cs) · [请求发送](Runtime/Scripts/Session/OutboundCalls.cs)

恢复凭据允许持有者接回原会话。现有 TCP 传输是明文，请在可信网络或加密隧道中使用；凭据仅存于内存，服务端重启后失效。

## Session 心跳

每个已连接的 Session 单独记录上一次收到完整帧的单调时钟时间。默认连续 15 秒未收包时主动发送一个空正文 Ping；对端收到后回复空正文 Pong。探测期间收到任何完整的合法帧均视为连接活跃。两端可同时发起探测。

探测窗口默认为 10 秒，从 Ping 开始排队写入时计时。窗口结束时仍未收到帧，或写 Ping 超时，Session 会关闭套接字。普通会话以 `HEARTBEAT_TIMEOUT` 结束，可恢复会话进入挂起状态。业务会话可覆写 `HeartbeatIdleMilliseconds` 和 `HeartbeatTimeoutMilliseconds`，在 Attach 时读取配置。计时独立于 Unity 的 Update 和 timeScale；关闭事件随后在宿主线程派发。释放 Session 会同时取消心跳等待。

有关固定帧头、操作码和待实现的 Channel、广播模式，见 [TCP 帧协议 v6](Documentation/README.md)。
