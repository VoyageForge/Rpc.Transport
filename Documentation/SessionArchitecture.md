# 双向 RPC 的职责边界与会话生命周期

## 从第一次调用开始

[Echo 示例](../Samples~/Echo/Echo.cs) 中，`EchoServer.Start(port)` 创建并注册本机 TCP 服务，`EchoClient.ConnectAsync(port)` 返回已经握手的会话。生成的 `EchoClient` 直接继承 `Session`，调用 `EchoAsync` 与通过 `Remote<IEchoApi>()` 调用走同一条路径。

```mermaid
sequenceDiagram
    participant Demo as EchoDemo
    participant Client as EchoClient
    participant Server as TcpServer
    participant Session as 服务端 Session
    participant Controller as EchoController
    Demo->>Server: EchoServer.Start(9000)
    Demo->>Client: ConnectAsync(9000)
    Client->>Server: SessionOpen(Echo)
    Server->>Session: 创建并绑定路由
    Server-->>Client: SessionReady
    Client-->>Demo: 返回已连接的客户端
    Demo->>Client: EchoAsync(message)
    Client->>Session: TCP 请求
    Session->>Controller: EchoAsync(message)
    Controller-->>Session: 返回 message
    Session-->>Client: TCP 响应
    Client-->>Demo: 返回结果
```

## 自定义会话

调用本地 Controller 用 `Local<T>()`，调用对端用 `Remote<T>()`。判断能否发送请求用 `IsConnected`，排查连接过程用 `State`。通常只需要处理 `Connected`、`Suspended`、`Resumed` 和 `Terminated`。框架内部的通道和分发器由会话自动创建。

```mermaid
flowchart TB
    App[业务代码] --> S["Session · 状态、黑板与远端代理"]
    Peer["RpcClient / RpcServer"] -->|接入或恢复| S
    S -->|Local / InvokeAsync| D["RpcDispatcher · 路由与 CallId"]
    S -->|绑定或替换| C["RpcChannel · 在途调用与心跳"]
    D -->|出站| C
    C -->|入站| D
    D -->|Local| E["LocalExecutor · Controller 工厂"]
    C <-->|完整字节包| T["ConnectionBase / TcpConnection"]
```

同一条 TCP 连接两端各自拥有一套上述对象。原客户端恢复成功后，两端保留各自的 Session、代理、黑板和调用编号，替换 RpcChannel 和物理连接。旧通道的等待项随断线结束，框架不会重放旧请求。

## 状态怎么读

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> Connecting: 预建会话发起 ConnectAsync
    Connecting --> Created: 首次拨号失败或取消
    Connecting --> Connected: 握手通过
    Created --> Connected: 工厂接入或直接 Attach
    Connected --> Suspended: 可恢复连接中断
    Suspended --> Reconnecting: 开始恢复
    Reconnecting --> Suspended: 暂时失败
    Reconnecting --> Connected: 原实例接入成功
    Suspended --> Closed: 窗口到期或主动结束
    Reconnecting --> Closed: 窗口到期或客户端收到拒绝
    Connected --> Closing: 主动或对端关闭
    Closing --> Closed: 确认、超时或断线
    Connected --> Closed: 直接 Attach 后断线
    Closed --> [*]
```

`IsSuspended` 在 `Suspended` 和 `Reconnecting` 都为真，恢复尝试沿用原截止时间。`Session.Connection` 只在有可用连接时返回实例。`Dispose()` 可以从任意阶段永久结束会话。

客户端通过 `session.ConnectAsync` 拨号时，预建实例可以观察到 `Connecting`。使用端点工厂时，客户端在收到 `SessionReady` 后才取出本地实例。服务端在收到 `SessionOpen` 后才按 Kind 创建实例或按凭据找回原实例。直接 `session.Attach(connection)` 跳过端点握手和恢复窗口。

## 维护时从哪里开始

| 对象 | 持有的状态 | 何时创建、何时结束 |
|---|---|---|
| [Session](../Runtime/Scripts/Session/Session.cs) | 业务黑板、代理、生命周期回调 | 业务预建或端点工厂创建。同一实例可跨连接存活。 |
| [Session 的状态迁移](../Runtime/Scripts/Session/Session.State.cs) | 当前状态、通道、恢复期限、关闭任务 | 由 Session 自身维护，事件和业务回调在 [Session.Lifecycle.cs](../Runtime/Scripts/Session/Session.Lifecycle.cs)。 |
| [RpcEventQueue](../Runtime/Scripts/Session/RpcEventQueue.cs) | 握手中的连接、待交付的回调 | 客户端、服务端各自持有。端口快捷入口使用 Unity 主线程或 .NET 串行调度。独立端点仍支持手动 Poll。 |
| [RpcDispatcher](../Runtime/Scripts/Session/RpcDispatcher.cs) | 方法注册表、Controller 工厂入口、CallId 计数器和主线程派发入口 | 跟随 Session。每次出站时读取当前可用通道。 |
| [RpcChannel](../Runtime/Scripts/Session/RpcChannel.cs) | OutboundCalls、InboundCalls、心跳和关闭确认 | 每次绑定创建，断开后清理本通道的等待项。 |
| [ConnectionBase](../Runtime/Scripts/Abstractions/ConnectionBase.cs) | 完整包接收回调、连接生命周期和关闭通知 | TCP 实现负责 socket、分帧和串行写入。握手与业务共用一次读循环。 |
| `RpcServer` / `RpcClient<TSession>` | 服务端持有 Kind 工厂表、会话与恢复凭据的映射；客户端持有拨号和重试状态 | 端点负责握手、接入或恢复会话。`Stop` 停止本次运行，`Dispose` 永久释放端点。 |
| `TcpRpcServerHost` | 本组件创建的监听端点 | 场景禁用或销毁时释放所持服务端。 |
| `RpcUnityDispatcher` | 主线程队列和 Unity 托管的端点 | 按帧预算交付网络事件和主线程调用，在退出播放或重载时关闭端点。独立客户端在 Unity 主线程构造时自动登记。 |

Connection 收到 `SessionOpen` 后，通过握手回调告知端点本次意图：空凭据申请新会话，携带凭据则请求恢复。由持有工厂表和凭据表的 RpcServer 校验 Kind、凭据、会话状态及是否已有恢复尝试，再决定创建、接回或拒绝。握手和业务收包沿用同一个读循环。

## 接收和发送怎样组织

物理层保留一个后台读循环和串行写入入口。读循环交付完整包，RPC 层按 CmdOp 分发。代码按调用发起方组织，同一张状态表的登记、查找和清理可以在一起阅读。

| 调用方向 | 一次调用的完整路径 |
|---|---|
| 本端发起 | RpcDispatcher 分配 CallId → 当前 RpcChannel 登记等待项 → 发送请求 → 收到响应后按 CallId 完成等待项。本地取消和连接关闭也在这里结束等待。 |
| 对端发起 | 收到请求 → 接收请求的 RpcChannel 建立取消作用域 → 根据 MethodId 解码参数并启动 Controller → 沿收到请求时的 Connection 发送响应。收到取消帧时通知对应的执行。 |

**以示例中的登录为例。** 服务端处理 `LoginAsync` 期间，会通过同一条连接反向调用客户端的 `WelcomeAsync`。读循环交付登录请求后必须能够继续收包，否则欢迎调用的响应无法被读取，登录也无法完成。标记为主线程执行的方法在后台解码参数后入队，队列负责启动业务代码，读循环可以继续处理响应、取消与心跳。[登录示例](../Samples~/BidirectionalSession/Server/AccountController.cs) · [主线程队列](../Runtime/Unity/RpcUnityDispatcher.cs)

## 断线、恢复与关闭

### 握手决定业务 Session 的创建时机

TCP 接通时只建立物理连接并开始握手。服务端收到并解析 `SessionOpen` 后，才根据 `SessionKind` 和恢复凭据选择业务 Session。

| 握手场景 | 服务端 | 客户端 |
|---|---|---|
| 首次连接 | 收到无凭据的 `SessionOpen`，确认 Kind 已注册后，构造对应的 `XXSession` 并发送 `SessionReady`。 | 使用 `session.ConnectAsync` 时绑定业务预先创建的实例；使用端点工厂时，在收到 `SessionReady` 后创建本地实例。 |
| 原客户端自动重连 | 校验 Kind 和凭据，取回挂起的原 Session 并绑定新连接。 | 收到 `SessionReady` 后将新连接绑定到原 Session。两端业务 Session 的构造次数均保持不变。 |
| 新客户端实例携带旧凭据接回 | 恢复凭据对应的原 Session。 | 新客户端没有本地旧实例，收到有效的 `SessionReady` 后才构造本地 Session。 |

握手阶段收到 `ResumeBusy` 或 `ResumeRejected` 时，本次尝试不会触发业务 Session 构造。验收时可在工厂中计数：同一客户端首次连接成功后，两端计数各为 1；自动重连成功后仍各为 1，且两端各自持有原实例。[服务端处理 SessionOpen](../Runtime/Scripts/Session/RpcServer.cs) · [客户端处理 SessionReady](../Runtime/Scripts/Session/RpcClient.cs)

### 接管时序

以挂起的 Session A 为例，新连接通过校验后，服务端先为这次恢复占位。并发接管返回 `ResumeBusy`。写出 `SessionReady` 并确认激活后，A 才启用新 Connection 收发业务。确认或激活失败时释放候选连接并解除占位，A 继续按原恢复期限等待。

这里的“先”指服务端先校验通过并登记占位的 `SessionOpen`。TCP 建连顺序、客户端发起时间都不能保证优先权。凭据副本与原凭据具有相同恢复资格，原持有者和副本持有者中任何一方都可能先恢复；另一方会收到 `ResumeBusy`。同一会话永久关闭后该凭据失效。

### 断线后的资源归属

[RpcClient](../Runtime/Scripts/Session/RpcClient.Reconnect.cs) 保存地址和凭据，处理挂起、重试退避、恢复握手和取消。服务端用已有的会话记录校验凭据。

- **临时断线。** ConnectionBase 取消连接生命周期令牌，通知 RpcChannel 清理出站等待项。通道调用 `Session.Lost`，只有当前连接的断开才能改变会话状态。随后才交付连接对外的 `Disconnected` 事件。端点在宿主线程交付会话事件。
- **恢复成功。** 新的出站调用使用 Session 当前的 Connection，CallId 继续递增。旧请求的响应始终交给当初收包的 Connection；旧连接迟到的断开回调或心跳超时只清理旧连接。
- **主动退出。** Unity 管理器停止接收新的主线程任务并释放托管端点。端点终止监听、拨号及恢复尝试，关闭握手中的连接和已拥有的 Session。重复进入关闭路径应当安全，关闭动作应能唤醒正在等待网络 I/O 的任务。

## 生成器的模块归属

### 当前实现

ControllerRpcGenerator 的源码、Analyzer DLL、构建脚本及配套说明随 Rpc.Transport 发布。Session 构造函数、远端代理、MethodId、入站分发和 MemoryPack DTO 共同服务于网络调用。生成器继续在一次编译中生成 DTO 并调用 MemoryPack 生成逻辑。收发端复用契约接口上的 DTO，入站分发归 Controller，业务侧的 `partial` 继续承载生成成员。

`Rpc.Executor` 持有 `ControllerBase`、本地工厂注册和 `Local<T>()`。`Rpc.Console` 使用本地执行器，并持有自己的命令生成器。生成的 `RegisterRpc` 可以调用 Executor 注册工厂，同时由 Transport 登记 MethodId 路由。这两次注册分别按 Controller 类型和协议方法编号查询。

### 已确定的设计：只有 RPC 方法生成描述符

**本地调用。** `session.Local<UserController>().Login(user, password)` 先通过工厂取得当前 Session 的 Controller 实例，随后由 C# 直接调用手写的 `Login`。普通 `executor.Local<T>()` 也遵循这个约定。`ControllerBase` 和 `LocalExecutor` 只负责本地 Controller 的类型与实例获取。方法描述、按 MethodId 查表和参数解码均属于 Transport。

**远端调用。** `session.Remote<IUserApi>().Login(user, password)` 由 Transport 生成的契约代理封包。接收端根据具体 Controller 实现的 `[RpcInterface]` 接口生成方法描述符。字段与分发方法都放进所属 Controller 的部分声明，普通本地方法仍可直接调用。

以下是目标生成形态的节选。假设 `UserController.Login` 实现了 `IUserApi.Login` 并采用默认后台分发，`LoginMethodId` 表示生成器按完整协议签名计算的常量。

```csharp
partial class UserController
{
    private static readonly RpcMethodDescriptor LoginRpcProxyDescriptor = new RpcMethodDescriptor
    {
        MethodId = LoginMethodId,
        ControllerName = "User",
        MethodName = "Login",
        Handler = LoginRpcProxy
    };
}
```

生成的 `UserController.RegisterRpc` 登记 Controller 工厂，并将 `LoginRpcProxyDescriptor` 加入当前注册表。描述符可跨 Session 复用；代理在每次请求到达时使用调用参数里的 Session 取得 Controller。主线程方法登记对应的准备委托，在后台解码并按既有队列策略启动调用。请求对象和内部代理仅供生成代码使用。

**实施状态。** 当前生成器在每次 `RegisterRpc` 时创建描述符。上述静态只读字段是下一步生成目标。`readonly` 只固定字段引用；跨 Session 共享前，还需保证 `RpcMethodDescriptor` 的路由数据和委托在构造后不可修改，并避免捕获具体 Session、Controller 或工厂。

## 参考设计

- **StreamJsonRpc** 把完整消息的读写放在消息处理器里，串行化并发写入，RPC 层处理调用。可借鉴其物理收发和调用语义的边界。[扩展文档](https://github.com/microsoft/vs-streamjsonrpc/blob/main/docfx/docs/extensibility.md) · [MessageHandlerBase](https://microsoft.github.io/vs-streamjsonrpc/api/StreamJsonRpc.MessageHandlerBase.html)
- **SignalR** 的 C# 客户端在普通断线重连路径中清理当前连接的在途调用，再决定关闭或重连。可借鉴其等待项与本次连接共同结束的做法。VoyageForge 的原 Session 恢复及 CallId 延续沿用本项目的协议约定。[客户端连接清理](https://github.com/dotnet/aspnetcore/blob/main/src/SignalR/clients/csharp/Client.Core/src/HubConnection.cs#L1880-L1909)
- **Mirror** 在管理器的 Unity 退出回调中依次停止客户端和服务端。可借鉴其宿主触发关闭、端点落实资源回收的分工。[NetworkManager 退出流程](https://github.com/MirrorNetworking/Mirror/blob/master/Assets/Mirror/Core/NetworkManager.cs#L590-L612)

## 验收场景

1. 用回环测试验证正常调用、反向调用和取消，再验证断线后的黑板与代理仍可使用。
2. 覆盖“旧请求在新连接接管后才返回”，确认旧响应无法写入新连接、旧断开回调无法挂起已恢复的 Session；覆盖“退出播放时仍在等待握手或 RPC”，确认等待项结束、socket 释放、监听端口可立即复用。
3. 分别验证 Console 加 Executor 可以运行本地命令，以及安装 Transport 后业务程序集可以一次编译生成代理、DTO 和入站分发。迁移前后同一契约的 MethodId 应一致。
4. 验证 Unity 客户端的托管裁剪。在空项目中让业务程序集只引用 Transport 核心和 Executor，场景不挂 RPC 组件，不添加 `link.xml`。用 IL2CPP 和 High 裁剪级别构建 Player，检查 `ManagedStripped` 中包含 `VoyageForge.Rpc.Transport.Unity.dll`，启动清单中包含 `RpcUnityDispatcher.ResetQuitFlag`。运行时只轮询回环服务端，确认客户端在主线程收到 `Connected`，并能在主线程执行服务端发起的 `GetDeviceIdAsync` 并返回结果。
5. 在上述隔离项目的包副本中临时移除 `AlwaysLinkAssembly`，重新构建并确认裁剪产物中缺少 `VoyageForge.Rpc.Transport.Unity.dll`。无需启动服务端，分别验证 `new TcpRpcClient<TSession>(...)` 和 `await session.ConnectAsync(port)` 都在拨号前报告 `InvalidOperationException`，异常消息指出缺失的派发器及程序集，已有 Session 仍处于 `Created` 状态。
