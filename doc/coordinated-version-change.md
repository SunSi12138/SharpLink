# 在现有连接上协调服务换代

如果要把动态服务程序集从 R1 换成 R2，并让已准备的客户端代理在原连接上继续调用，使用 `ReplaceAssemblyCoordinatedAsync` 和 `JoinVersionChangeAsync`。例如，R2 只更换计价实现，契约与序列化保持不变。已获准开始执行的调用在 R1 完成，恢复路由后的新调用进入 R2。换代不保证每一刻都能接受新调用。

这套流程适用于同一 [Protocol v3](protocol-v3.md) 连接上的兼容实现替换。SharpLink 4.0 和 4.1 均使用 Generated API 6。客户端须已安装兼容的动态契约，服务端须在本地取得 R2 程序集。R2 必须保留整个注册组的契约集合、服务端契约类型和程序集哈希。协调过程不会下载程序集、跨主版本转换协议或把固定代理迁移到另一条连接。NativeAOT 可以查询预编译的静态库存，部署未知程序集时需要替换进程并排空旧进程。

如果要让主代和候选代并存并逐步调整流量，参见[灰度替换动态服务](migration.md#在-4x-内灰度替换动态服务)。灰度和这里的协调换代使用不同的控制入口。

## 在握手前启用协调

服务端须在正向握手中取得未过期的认证身份。认证提供程序应返回 `SharpLinkAuthenticationResult.Authenticate(context)`。只返回 `SharpLinkAuthenticationResult.Success` 不会提供版本协调所需的身份，见[服务端认证](security.md#server-认证)。

客户端导入 `SharpLink.Client`，服务端导入 `SharpLink.Server`。两端都导入 `SharpLink.Abstractions.Versioning` 以使用模式和参与者类型。客户端还需导入 `SharpLink.Abstractions.Generated`，以便在 `ISharpLinkClient` 上调用 `GetLocalContract<T>()`。

分别在服务端开始接受连接、客户端开始连接之前配置本端的协调模式。

```csharp
// 服务端进程
server.SetVersionCoordinationMode(SharpLinkVersionCoordinationMode.Automatic);

// 客户端进程
client.SetVersionCoordinationMode(SharpLinkVersionCoordinationMode.Automatic);
```

默认值是 `Disabled`。`Automatic` 仍要求两端应用显式参加同一次换代。人工审批使用 `Manual`，在下列两个协调调用中都传入 `approveLocally`，按本端政策返回 `Approve`、`Reject` 或 `Defer`。回调须响应取消。修改模式不会给已有连接补充握手能力。

## 服务端何时可以查询客户端

服务端从 `server.GetVersionPeers()` 选择已认证的物理连接，用 `await server.QueryPeerVersionInventoryAsync(session, cancellationToken)` 查询客户端当前注册的契约。4.1 服务端在协商了契约清单时，先把初始清单放入发送队列，再开放版本查询和协调。此时客户端可能仍在等待握手未容纳的 Bind 回执。查询成功只确认对端注册情况，业务路由是否就绪仍由客户端检查。

4.1 客户端在握手协商成功后就能处理版本查询和协调邀请，包括 4.0 服务端在初始清单前发出的请求。邀请仍受协商能力、会话身份和本端参与策略约束。

**连接 4.0 客户端时**，请等应用确认该物理连接已完成建连，再从服务端发起版本查询或协调。例如，客户端在 `ConnectAsync` 完成后主动发送就绪通知。服务端仅凭 `GetVersionPeers()` 无法判断 4.0 客户端是否仍在等待补绑回执。过早发送可能导致客户端以 `ProtocolViolation` 终止连接。扩容或重连得到的新物理连接需单独确认。

## 让两端加入同一次换代

以下是只有一个相关客户端连接、由服务端发起的 Automatic 例子。`IPricing` 是应用已安装的动态契约。`oldAssembly` 是已注册的 R1，`newAssembly` 是应用加载的 R2。两个代码块在各自进程中由同一个发布操作启动，不要先等待其中一端执行完才启动另一端。`cancellationToken` 是应用对此次操作的取消令牌。

普通 RPC 可按需绑定。此处显式准备代理，以确保换代前已有目标契约的源路由。客户端从库存回执取得当前物理连接选择器。

```csharp
var proxy = client.CreateProxy<IPricing>();
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);

var peer = await client.QueryPeerVersionInventoryAsync(cancellationToken);
var session = peer.Session ?? throw new InvalidOperationException("没有可用的物理连接。");
var participant = new SharpLinkVersionParticipant(session, SharpLinkVersionInitiator.Server);
var joined = await client.JoinVersionChangeAsync(
    client.GetLocalContract<IPricing>(), participant, cancellationToken: cancellationToken);
// joined.Resumed 为 true 后，原 proxy.Service 的新调用才会进入新路由。
```

服务端用本端看到的同一物理连接启动替换。从目标契约的生成 Manifest 描述符取得 `ContractId`。它指向本次要恢复的动态契约，实际替换的是整个注册组。

```csharp
var session = server.GetVersionPeers().Single(); // 此示例只有一条 Ready 连接。
var participant = new SharpLinkVersionParticipant(session, SharpLinkVersionInitiator.Server);
var changed = await server.ReplaceAssemblyCoordinatedAsync(
    oldAssembly, newAssembly, contractId, [participant], TimeSpan.FromSeconds(5),
    cancellationToken: cancellationToken);
```

恰有一条 Ready 连接时，固定客户端和集群客户端都可以直接查询库存或声明目标。有多条 Ready 连接时，通过 `GetVersionConnections()` 选中当前会话，再使用带选择器的版本查询或声明。重连后重新选择。服务端参与者列表必须包含所有仍对该组任一服务保有打开绑定、且支持协调的连接，包括只绑定同组其他契约的连接。首个参与者决定服务端能否发布。其余参与者各自决定能否恢复，不能否决已经发布的 R2。

已激活的连接可以在原连接上为同组其他契约重新准备。R2 已发布但跟随连接未获激活时（例如跟随者拒绝、暂缓，或没有目标契约的源绑定），整组 R2 在该物理连接上仍不可准备。独立注册组仍可调用。若应用随后决定使用 R2，先取得新物理连接，再准备该组的代理。

同一连接正在为另一契约准备或释放绑定时，换代可能在冻结旧路由前返回 `SourceUnavailable`。已有路由不因此断开，等正在进行的操作结束后可以重新发起尝试。已经开始激活时，未准备的独立契约可能短暂收到 `ResourceExhausted`。等激活结束后重试 `PrepareAsync`。已有的独立路由仍可调用。

## 分开判断发布、恢复和排空

| 要确认的状态 | 看哪里 |
|---|---|
| 服务端是否发布了 R2 | `changed.Replacement.Succeeded`。没有返回结果时查服务端 `GetLocalVersionInventory()`。同一个 `AssemblyHash` 仍可能对应不同 `RegistrationId`。 |
| 指定客户端是否可以继续调用 | 客户端 `joined.Resumed`。服务端 `changed.Peers[i].ActivationSent` 只表示发出了激活，不是客户端已恢复的回执。 |
| R1 的框架引用是否已释放 | `changed.Replacement.ReferencesReleased` 和 `RemainingCalls` / `RemainingStreams`。到排空时限仍未释放，框架会继续清理。应用还须释放自己的引用才能卸载 ALC。 |

## 排空期间的控制消息

### 服务端发送 GoAway 前

4.1 服务端发送 GoAway 前，会等本连接上已登记的版本查询和协调帧实际写出，包括激活通知 `Activated`。调用方取消等待时，已入队的帧仍由发送泵负责。GoAway 无需等待远端查询结果或人工审批。强制停机和物理连接故障仍可中止写出。

排空时，若当前协商阶段允许服务端拒绝，服务端会在 GoAway 前发送一次 `Declined`。即使排空与协调帧写出重叠，服务端也会在该帧写出后核对已收到的最新投票。服务端发起的候选若已发出，旧版客户端需要先收到同一次换代的 `Propose`，随后才能接收拒绝。这一过程不会触发新审批或开放候选路由。

4.0 客户端收到 GoAway 后不再接受版本查询或协调帧。此时尚无合法拒绝机会的协商，旧客户端仍可能等到自身控制超时并断开物理连接。如果旧客户端已发送 Ready，但处理拒绝时已读到 GoAway，旧客户端还可能在释放原绑定时提前断开。两种情况都可能中断尚未完成的流。4.0 服务端也可能因等待投票超时，或因发送提案、拒绝时会话已离开 Ready 而关闭连接。仅升级客户端也无法保证同一连接上的长流能正常结束。混合部署时，建议在安排连接排空前完成换代或撤销尚未开始的换代计划。

### 客户端退出旧连接时

缩小连接池或刷新客户端连接时，旧连接上的调用可以继续完成。正在等待库存、Schema 或目标声明的调用可能收到 `Unavailable`。请在新的就绪连接上重新查询。

客户端已经用 `Enrolled` 加入由自己发起的换代时，4.0 服务端仍会严格等待 `Propose`。如果此时客户端开始排空，它只对身份完全匹配的候选补齐这一步。收到 `Prepare` 后，客户端回复 `Declined`，不会为此启动审批、发送 `Ready` 或恢复路由。没有协商入组能力时，排空中的客户端不会自动发起提议。

客户端处理对端的 `GoAway` 后，只校验随后到达的库存查询和协调消息，不再回复。已入队的帧无法撤回。在处理 `GoAway` 前已开始发送的库存查询回复，包括读循环仍在等待发送容量的回复，可能与旧服务端停机交错，导致旧端关闭连接。

## 中断后的恢复

`Defer` 会结束当前尝试。下次尝试需要重新审批。发布一旦提交，不因等待被取消而回滚。`ObserveVersionChanges` 通知可能丢失，`Completed` 也只反映本端进度。遇到超时、取消或断连时，先核对状态再决定是否重试。

1. 在服务端读取 `GetLocalVersionInventory()`，核对目标注册的 `RegistrationId`。仅在同一 `PublisherEpoch` 内比较 `Revision`。
2. 确认客户端当前物理连接并重新查询远端库存。若 R2 已发布，检查该连接是否获准恢复。原连接没有获得激活时，改用新连接准备目标代理。
3. 若仍是 R1 且旧路由已被冻结，先重新准备代理。确定仍要替换时，再启动一次新的协调尝试。

只需交换自定义部署清单时，可在应用中定义独立的[部署清单 RPC](generation-control.md)。该调用不会安装程序集或恢复受协调的路由。
