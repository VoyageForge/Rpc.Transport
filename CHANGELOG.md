# Changelog

## 0.8.1

- Unity Player 创建客户端时会检查主线程派发器。若启动注册尚未完成或 Unity 集成程序集被裁掉，构造函数会在拨号前抛出 `InvalidOperationException`，通过 `ConnectAsync()` 连接时可在 `await` 处捕获该异常。

## 0.8.0

- 更新 Rpc.Executor 依赖至 0.7.0。TCP 帧格式沿用 v6。
- **迁移** 移除公开基类 `RpcPeer<TSession>`。服务端改用 `RpcServer`，客户端改用 `RpcClient<TSession>`，仅需释放端点时可用 `IDisposable`。场景宿主的 `Track` 接受 `RpcServer`。
- 由 `Session` 管理生命周期，`RpcClient<TSession>` 负责断线恢复。新增只读 `Session.State`，可区分首次拨号、在线、挂起、重连和关闭阶段。保留既有会话回调。
- 新增 `Session.InboundRequested` 事件，匹配到入站方法后、调用 Controller 前触发，便于按会话记录操作。
- 为单个 RPC 接口生成客户端和服务端入口，指定端口即可在本机启动、连接和调用。新增 .NET 10 工程和 Unity、.NET 共用的 Echo 示例，默认使用本机空闲端口。
- 双向会话示例的 Unity 场景和 .NET 入口共用调度与握手逻辑，`DirectAttach` 目录收录原 Executor 的直接接管示例。聊天室增加双客户端调用示例。
- 修复 Unity 客户端只引用通讯核心时，IL2CPP 构建可能裁掉主线程派发器，导致握手成功后收不到 `Connected` 和服务端反向调用的问题。

## 0.7.0

- Session 增加就绪、掉线、恢复尝试、失败、恢复成功和永久结束的覆写函数与实例事件。

- 客户端可提前创建业务 Session，使用 TCP ConnectAsync 完成握手。自动恢复默认关闭，挂起后可通过 ReconnectAsync 手动恢复。
- TCP 协议升级为 v6。客户端与服务端都可通过 CloseAsync 发起永久关闭并等待确认；同步 Dispose 仍支持 Unity 退出时立即释放。

## 0.6.0

- 入站路由由 Controller 实现的共享 RPC 接口生成。迁移时移除实现侧的协议标记，需要整类主线程调度时继承 `MainThreadRpcControllerBase`。

- RPC 接口特性由 `[RpcContract]` 更名为 `[RpcInterface]`。升级时同步替换接口标注，协议名称和 MethodId 保持一致。

- 握手等待默认 15 秒。服务端与客户端可以分别设置 `HandshakeTimeoutMilliseconds`，Unity 服务端宿主支持 Inspector 配置。

- 移除旧的 `RpcNetworkManager` 和 `VoyageForge.Rpc.Transport.Tcp.RpcClient<T>`。Unity 服务端使用 `TcpRpcServerHost`，独立客户端使用 `TcpRpcClient<T>`，主线程事件由 `RpcUnityDispatcher` 交付。
- TCP 帧升至 v5。SessionOpen 统一携带 Kind、重连凭据和可空的 Hello 正文，SessionReady 支持返回对端介绍。
- 生成的 Session 使用公开构造函数。泛型 Session 在首次握手调用 `OnSessionCreated`，恢复时可通过 `AcceptResumeHello` 校验身份。每条连接独立调度和取消后台心跳。

- MethodId v3 将方法声明的完整返回类型纳入签名。运行时手动计算编号须提供返回类型，通信两端须使用新生成器重新编译。
- TCP 在后台接受连接，Unity 管理器按帧预算交付网络事件与标记为 `RunOnMainThread` 的入站调用。

- 使用 `ConfigureSessions(RpcServer server)` 为每个服务端注册 Kind 和工厂，统一独立与托管端点的会话分发。

## 0.5.0

- TCP 监听和拨号分别使用 TcpServer 和 RpcClient<TSession>，生命周期入口为 Start、Stop 和 Dispose。
- Unity 场景通过 RpcNetworkManager.CreateSession 按类型创建会话。托管端点随管理器退出，独立端点由调用者释放。
- TCP 帧协议为 v4，SessionOpen 使用 MemoryPack 正文携带会话类型和恢复凭据。升级时请同步更新通信两端。

## 0.4.2

- 将 Session、RpcControllerRegistry、RpcMethodDescriptor、RpcContractAttribute、RpcSessionAttribute、RpcApiAttribute、SessionRequest、SessionResponse、SessionCancelRequest、RpcSessionException、MethodIdHasher 等公开类型统一移动到 `VoyageForge.Rpc.Transport` 根命名空间。
- 补回并重写双向 Session Sample，移除旧 ControllerMap / TcpRpcTransport / 内置鉴权示例。
- 在 UPM Samples 列表中注册 `BidirectionalSession` 示例；该示例使用 Rpc.Executor 生成 Session 工厂和代理。

## 0.4.1

- 将传输关联字段 `RequestId` 更名为 `CallId`，明确它只用于请求/响应关联与取消。
- 移除接收端对重复 CallId 的拒绝逻辑；运行时不缓存调用结果，也不执行请求去重。
- 修正 MemoryPackSerializer 全限定名，并修正 asmdef 对 MemoryPack.Core.dll 的引用配置。

## 0.4.0

- 移除旧通用 TCP Client/Server Transport 与 Serializer 通道。
- 帧协议版本提升到 2，拒绝与旧版握手/传输协议混用。
- 统一双端 Session，支持双向 RPC。
- 移除握手鉴权、权限下发及 SessionId 管理实现。
- Session 增加实例级 Blackboard。
- 新增 RpcCancel 帧，将调用方 CancellationToken 取消通知传递到远端请求处理器。
- 移除 ControllerMap 和 TcpSession<TControllerMap>。
