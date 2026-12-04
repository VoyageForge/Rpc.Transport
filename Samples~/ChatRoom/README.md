# 多客户端聊天室

在 Package Manager 的 VoyageForge RPC Transport → Samples 中导入「多客户端聊天室」，打开 `Scenes/ChatRoom.unity` 并进入 Play。场景在回环地址的空闲端口启动 TCP 服务端，同时打开第一个访客标签。TestDepot 中可直接从 `Assets/Samples/VoyageForge RPC Transport/ChatRoom/Scenes` 打开场景。

1. 房间列表每页 4 条，初始有 6 个房间。用「上一页」「下一页」翻页；「刷新」重新查询当前页和在线人数。
2. 输入房间名并点击「创建」。列表跳到新房间所在页，点击「加入」后即可发消息。
3. 点击「＋ 新客户端」，在新标签里加入同一房间。切回第一个客户端发送消息，第二个标签在后台也会收到推送。再开一个访客加入其他房间，可以验证消息隔离。
4. 「关闭客户端」只结束该标签的会话。退出 Play 或禁用面板会释放全部连接和监听器。房间和消息仅存在于本次运行中。

共享的 `IChatRoomsApi` 定义分页查询、创建、加入与发送。服务端分页按创建顺序，页码从 1 开始，越界请求返回最近的有效页。活动房间和昵称来自服务端会话。发消息时服务端只对同房在线成员调用 `Remote<IChatInboxApi>()`，发送者也通过该回调看到自己的消息。

每个标签持有独立的 `ChatClientSession`、页码、输入框和最近 100 条收件记录。切换房间会展示本客户端在该房间收到的记录。界面由 `UI/ChatRoom.uxml`、`UI/ChatClient.uxml` 与 `UI/ChatRoom.uss` 定义。
