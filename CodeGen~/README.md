# RPC 编译期生成

声明 RPC 的顶层类型使用 `partial`。修改业务声明并保存即可。Unity 编译对应程序集时，Roslyn 在内存中合并以下成员：

| 声明 | 同一个类型中生成的成员 |
|---|---|
| 契约接口 | 调用侧参数 DTO，例如 `IAccountApi.LoginRequest` |
| Controller | 接口方法注册和强类型分发 |
| Session | 公开构造函数、Controller 装配和出站代理 |

在支持 Roslyn 生成文档的 IDE 中，从生成成员转到定义可阅读对应类型的 `*.Rpc.g.cs`。这些是编译器文档，生成器不会写回项目源文件。

同一轮中的其他生成器看不到 RPC 生成的 DTO。RPC 生成器将 DTO 语法树加入内存中的编译模型，调用 MemoryPack.Generator 的 TypeMeta 生成 formatter，再交给当前编译。修改生成器本身时，运行包根目录的 `Build-CodeGen.ps1` 构建和部署 Analyzer。当前生成器项目引用 MemoryPack.Generator 1.22.0。

生成器中的 `EmitSession` 根据绑定特性生成公开构造函数，`EmitController` 生成 `RegisterRpc` 和各方法的 `Dispatch…Async`。排查入站调用时，先检查 Session 是否绑定目标 Controller，再检查注册的 MethodId 和分发委托。[生成器实现](Rpc.Transport.CodeGen/RpcPartialEmitter.cs)

## 单接口快捷入口

- `I名称Api` 生成 `名称Client`，该类直接继承 Session 并实现契约。方法和显式 Session 的代理共用同一段生成逻辑。仅包含无参方法的接口也可以生成入口。
- `名称Controller` 只实现一个 RPC 契约且有 public 或 internal 无参构造时，生成 `名称Server`。双方按契约上的协议名握手，Controller 类名只影响服务端入口的命名。
- 同一命名空间已存在同名类型时，保留手写类型。契约方法名与 Session 成员、客户端类型名或 `ConnectAsync` 冲突时，使用显式 Session 和 `Remote<T>()` 调用。
- [快捷入口生成逻辑](Rpc.Transport.CodeGen/RpcPartialEmitter.EntryPoints.cs) 按声明生成代码。MemoryPack 的目标框架选项来自业务程序集的编译符号，Unity 和 .NET 共享分析器。

## 自定义 Session

用户只编写两类代码：

1. 双方共享 RPC 契约接口，调用方在自己的 `Session` 子类上选择要调用的远端 API。
2. 被调用方在具体的 partial Controller 上实现共享接口。

```csharp
// 调用方：只声明协议和 Session 所拥有的 API。
[RpcInterface("Session")]
public partial interface ISessionApi
{
    Task<string> LoginAsync(string userId, string token, CancellationToken ct);
}

[RpcApi(typeof(ISessionApi))]
[RpcControllerBinding(typeof(SessionController))]
public partial class GameSession : Session { }

// 被调用方实现同一份契约。
public partial class SessionController : RpcControllerBase, ISessionApi
{
    public Task<string> LoginAsync(string account, string credential, CancellationToken ct)
    {
        // 当前请求对应的 Session 可通过 Session 属性访问。
        return Task.FromResult("Connected: " + account);
    }
}
```

Session 的 partial 声明直接提供创建入口：

```csharp
using var session = new GameSession();
session.Attach(tcpClient);
string result = await session.Remote<ISessionApi>().LoginAsync(userId, token, ct);
```

构造函数为当前实例配置代理和路由。调用代理会创建 DTO 并打包参数。不同 Session 类型可以声明不同的 `[RpcApi]`，每个实例拥有自己的代理和 Blackboard。业务程序集需要能访问 `MemoryPack.Core.dll`，生成代码会直接调用 `global::MemoryPack.MemoryPackSerializer`。MemoryPack 运行时必须通过 NuGetForUnity 安装 NuGet 包 `MemoryPack`；仅安装 `MemoryPack.Unity` 扩展不足以提供核心序列化 API。注意 `MemoryPack.Core.dll` 是预编译 DLL：默认 asmdef（`overrideReferences: false`）会自动引用预编译程序集，不要把 `MemoryPack.Core` 填入 `references`；若启用了 `overrideReferences: true`，请将 `MemoryPack.Core.dll` 添加到 `precompiledReferences`。

## 双端协议约定

- API 接口使用 `[RpcInterface("名称")]` 声明协议 Controller 名称。
- 具体 Controller 继承 `RpcControllerBase` 并实现一个或多个 RPC 接口。
- 生成器仅登记共享接口中的方法；需要自定义协议方法名时，在接口成员上使用 `[RpcMethod("协议方法名")]`。
- 参数类型与声明顺序必须一致，返回类型也必须一致；参数变量名称可以不同。
- 只支持 `Task` / `Task<T>`，最多 7 个业务参数；`CancellationToken` 可选且必须是最后一个参数。
- `CancellationToken` 不进入 DTO 和 MethodId；本地取消会通过 `RpcCancel` 通知对端，远端 Controller 收到取消后可通过自己的 `CancellationToken` 协作终止执行。
- 收发两端使用接口上生成的同一个 DTO，属性顺序与业务参数一致。
- 0 个业务参数使用空 Payload；有参数时在所属类型中生成 DTO，并在同一轮编译中调用 MemoryPack 生成序列化实现。

MethodId 使用 FNV-1a 64，v3 协议 Key 依次包含版本、Controller 名称、方法名、按顺序排列的业务参数类型以及方法声明的完整返回类型。生成器从 Roslyn 方法符号读取返回类型并使用与参数相同的规范化规则，例如 `Task<string>` 记为 `global::System.Threading.Tasks.Task<string>`。升级后两端都需要使用新生成器重新编译。不要仅通过更改方法参数顺序来做无兼容升级；协议变更应按应用版本策略管理。

## Session 与权限

客户端和服务端都继承 Transport 的 `Session`。两端可以使用不同的派生类型，各自声明远端契约和本地 Controller。逻辑会话持有独立的 `Blackboard`，断线恢复后继续使用原实例。

RPC Runtime 不实现登录、鉴权、权限下发或权限校验。应用可以把用户上下文、鉴权委托或权限数据放入 `Session.Blackboard`，并在自己的 Controller 中判断。Blackboard 容器并发安全，但其中对象的线程安全由应用负责。

## 本地 Controller 注册

Session 上的 `[RpcControllerBinding]` 决定入站路由。构造函数为每种 Controller 传入强类型工厂。默认使用可访问的无参构造函数，也可以传入自己的工厂。控制器由工厂按调用解析，入站分发与 session.Local<T>() 共用注册信息。
