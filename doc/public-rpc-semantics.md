# Public RPC semantics

以下说明适用于 5.0 候选版的 `SharpLinkNode` 与 [协议 v4](protocol-v4.md)。调用示例见[调用、流式与取消](calls-and-streaming.md)。4.x 应用请查阅[旧版语义](#4x-公开语义)，两个版本的端点需分开部署。

## 5.0 会话与代理

先启动节点。需要独立会话用 `OpenSessionAsync`，复用活跃会话或共享拨号用 `ConnectAsync`。需要在端点发布会话前确认远端契约时，用构建器的 `RequireContract<T>(endpoint)`。业务代理用 `GetProxy<T>()`，需要预热或自定义选项时用 `CreateProxy<T>(options)`。

| 代理来源 | 准备和断线后的行为 |
| --- | --- |
| `session.CreateProxy<T>()` | 固定这条物理会话。断线后重新取得会话和代理。固定代理不接受连接池或等待重连选项 |
| `node.Peers.GetEndpoint(peerId, tenantId, requiredScope).CreateProxy<T>()` | 在符合条件的会话中准备，至少一条成功即可使用，后到的成功绑定可加入。新调用只在当前仍合格的已准备会话中选择 |
| `target.CreateProxy<T>()`，其中 `target` 是 `RpcTarget` | 按该目标的就绪条件检查候选会话。已提交的尝试和已开始的流留在原会话 |

默认按需绑定。并发等待者可共享一次绑定，每个等待者的取消令牌和截止时间独立生效。显式准备模式下，当活跃会话上缺少可用的准备结果时，调用返回 `NotPrepared`。逻辑目标可在自动绑定模式下启用 `WaitForReconnect`，只允许尚未提交过的调用在原预算内等待替代会话。

## 一次调用的时间预算

1. 代理调用时开始计时。所有调用形态都受 `NodeLimits.CallTimeout` 限制，默认 30 秒。方法指定的正超时和显式传入的 `call.ParentDeadline` 只能缩短期限。跨时钟传递剩余时长。之前单独执行的建连、握手和 `PrepareAsync` 各有自己的等待边界。
2. 按需绑定、重选会话、排队、发送、等待响应、输入和输出流以及重试退避共享这个截止时间。输出流延迟到首次读取才启动，等待首次读取的时间已经计入预算。
3. 发送器在提交请求前刷新剩余时长。此时已经过期或成功撤回的请求不会提交。接收节点在自己的单调时钟上按剩余时长和本地上限中较短者计时，等待服务准入也消耗这段时间。
4. 调用方取消获胜时抛出 `OperationCanceledException`，框架超时获胜时抛出代码为 `DeadlineExceeded` 的 `SharpLinkException`。请求一旦提交，取消、超时或断线都不能证明远端没有执行。处理器应主动观察取消令牌。

子调用需分别传入父期限和取消令牌。父期限可沿原会话使用，跨会话时要求主体、租户和权限集合相同，匿名来源仅限原会话。父期限不复制上游请求头或身份。参见[父期限适用范围测试](../test/SharpLink.IntegrationTests/NodeV5ParentScopeTests.cs)。

## 单向调用和流何时结束

- **单向调用**使用 `[Oneway]`。成功表示初始请求已在本地完成写入和刷新，有输入时还需完成本地生产。对端没有业务响应，应用无法据此判断远端是否准入、执行或提交。
- **输入流**在初始请求写出后按接收方授予的额度生产。每路输入独立结束。ClientStreaming 的响应可能在输入启动前就到达，也可能在上传中到达。提前响应会停止剩余上传，调用方可能先得到结果，生产者随后才退出。
- **输出流**只有读到正常结束才能确认成功。协议上先结束输出方向，再收到成功响应。错误可以终止已有输出，已交付的前缀不会重放。提前释放枚举器会放弃本次消费。重连和服务换代都不会迁移这条流。

## 何时允许重试

只有标记 `[Idempotent]` 的 Unary 可以自动重试。`NodeLimits.MaxIdempotentAttempts` 是包含首次的总次数，默认 1，可设为 1 至 10。单向调用和各类流都不自动重试。

- 本地尝试遇到 `ResourceExhausted` 或 `Unavailable` 时可能重试。已收到远端结果时，只有协议明确标记的执行前准入拒绝才允许重试。远端业务抛出同名错误、本地响应容量不足或解压、反序列化失败都不会因此重发。
- 退避前后检查原期限和取消。拨号端的逻辑目标可在重试时重新选择合格会话。固定代理和监听端发起的回调一旦提交，后续重试只能使用原会话的原绑定。绑定撤销后不能转到另一条连接继续该次回调。
- 传输失败时检查 `RpcDeliveryException.OutcomeUnknown`。值为 `true` 时，请求可能已经执行。替代会话准备失败或后一次准入被拒，仍无法确定前一次结果。涉及写入时，应按业务请求标识核对或去重。

## 已接收的压缩响应与取消

Unary 和 ClientStreaming 都可能返回一个压缩结果。处理取消时，要区分三个时间点。

| 时间点 | 可观察行为 |
| --- | --- |
| 结果尚未确定 | 取消先结束调用时，迟到的响应不会启动解压 |
| 已选定完整响应，等待解压 | 框架保留压缩输入，迟到的远端取消或断线不会中止处理。若等待方恢复执行时本地取消已发生，仍继续处理先选定的响应 |
| 正在本地解压 | 迟到的远端取消或断线仍不打断解压。调用方此时取消或原期限到期可中断解压。即使应用的取消回调阻塞了通知，框架也会在交出解压结果前复查原调用方令牌 |

可通过 `node.CompressionSnapshot` 检查节点两个方向的占用。`CompressedBytes` 包含等待解压的输入，`ActiveDecoders` 和 `ExpandedBytes` 分别反映正在解压的数量和保留的展开字节。提供程序尚未退出时，取消不会提前归还这些额度。成功后，展开缓冲区由读取方使用完再释放。若解压提供程序本身停止工作而调用没有取消，解压失败可报告 `DataLoss`。

结果可见、传输写入完成、服务释放可能发生在不同时间。服务端存在延后的清理时，框架等到服务清理和物理写入回执都结束才释放共享的取消令牌源。应用应让取消回调及时返回，避免在回调中同步等待本次调用的清理。

## 5.0 相关测试

- [准备与会话选择](../test/SharpLink.IntegrationTests/NodeV5PreparedCohortTests.cs)、[提交前取消](../test/SharpLink.IntegrationTests/NodeV5QueuedCallerTests.cs)、[准备、准入和退避共用预算](../test/SharpLink.IntegrationTests/NodeV5RetryBudgetTests.cs)
- [准入拒绝与提前响应](../test/SharpLink.IntegrationTests/NodeV5ObserverRetryTests.cs)、[重试选路与结果未知](../test/SharpLink.IntegrationTests/NodeV5RetryRouteTests.cs)、[流与换代](../test/SharpLink.IntegrationTests/NodeV5Tests.cs)
- [响应保留、断线和阻塞的取消回调](../test/SharpLink.IntegrationTests/NodeV5ReplyCompressionTests.cs)、[解压期间的取消和超时](../test/SharpLink.IntegrationTests/NodeV5ResponseDecodeTests.cs)、[服务清理和写入回执](../test/SharpLink.IntegrationTests/NodeV5ServiceCallbackTests.cs)

---

## 4.x 公开语义

以下内容记录旧版客户端、服务端和协议 v3 的评审依据。5.0 项目请查阅上面的[会话与代理](#50-会话与代理)。

从 SharpLink 4.1.0 起，代码评审按本文核对公开 RPC 行为。若实现、测试与本文出现冲突，先确认是否需要改变公开语义。语义变化必须在同一 PR 中更新测试和本文。

## Review quick reference

| Concern | Public semantic boundary |
| --- | --- |
| Deadline | 在逻辑调用创建时冻结为单调时钟 deadline；同一个 deadline 约束后续调用阶段和所有 retry，不会在重试、重选 endpoint 或 stream 启动后重新计时。此前的 `ConnectAsync`、transport dial、handshake、readiness wait 不属于这个 RPC deadline。 |
| `ConnectAsync` | 启动或加入 client 自己的连接生命周期；它不是“所有 endpoint 已 Ready”的屏障。需要 N 个 Ready endpoint 时使用 `WaitForReadinessAsync(N)`。 |
| `[OneWay]` | 成功只承诺本地发送边界成功，不承诺远端 handler 已执行，更不承诺业务成功。需要确认远端执行结果时使用 request/response RPC。 |
| Retry | 只有 `[Idempotent]` Unary 可重试。按需绑定发生在尝试循环之前。每次 retry 是新的物理 attempt，只能在该逻辑调用捕获的已准备连接中选择，并共享原 deadline。timeout/disconnect 不证明 Server 未执行过请求。 |
| Multi-cluster replace | 已取得的代理仍属于旧 child。要调用新 child，在切换后重新 `CreateProxy<T>()`，再通过 `Service` 调用。显式准备模式下先确认路由可用。 |
| Server module / endpoint update | 已发出的请求和流不会迁移。默认代理缺少可用路由时按需绑定。自动均衡代理直接复用新增连接上的握手授权，缺少授权时可选择[后台准备](resilience.md#自动准备新连接)。 |

## 1. Deadline、timeout 与 cancellation

### 1.1 Deadline 从哪里开始

Client 在**逻辑调用创建边界**解析 timeout，并用配置的 `TimeProvider` 单调时间生成绝对 `RpcDeadline`。它不是在真正 socket write、server admission 或第一次 retry 时才开始。

Timeout 来源按以下规则组合：

- 方法显式 `[Timeout(...)]` 优先于 client fallback。
- Unary 默认可以使用 `UseRequestTimeout(...)` 的 client fallback。
- OneWay 和三类 Streaming **不会自动继承 client fallback timeout**；要给这些调用固定 timeout，应在方法上使用 `[Timeout]`（无参数 `[Timeout]` 明确要求使用 client fallback）。
- [Peer 重入调用](peer-rpc.md#让重入调用共享截止时间)默认继承父调用剩余时间。其他嵌套调用需显式传入 `call.ParentDeadline` 才受父期限约束。框架取本地策略、自动继承和显式传入的期限中最早者。继承期限不传递身份、会话、metadata 或取消令牌。不同 `TimeProvider` 之间只投影“剩余时间”，不会制造额外预算。

`UseRequestTimeout()` 提供的是 client-wide Unary fallback，不应被当成业务 SLO 的替代品。需要更具体的服务/方法预算时，应使用方法 timeout 或显式传入父期限。

### 1.2 一个 deadline 覆盖哪些阶段

只要某阶段属于同一个逻辑调用，它就不会获得新的 timeout 窗口。当前实现用同一个 logical deadline 约束：

- 客户端拦截器继续执行前的检查，以及到达远端调用路径后等待按需绑定的时间；
- endpoint selection / endpoint admission 以及 admission 返回的 retry-after 等待；
- 选择等待型 pending-slot API 时的 slot wait；
- deadline-bearing request 的本地 emission/flush 等待；
- Unary response wait；
- 有 deadline 的 stream lifetime / producer progress；
- retry decision、backoff/jitter 和后续所有 attempts。

两个容易误读的本地容量边界：

- 标准 generated Unary 当前使用有界 pending table 的**立即租用**。pending capacity 已满时会本地 `ResourceExhausted(PendingRequestCapacity)`，并不会默认排队等 slot。只有明确选择 wait-for-slot 的内部/扩展路径才存在 pending-slot wait；这种 wait 仍受同一个 deadline 约束。
- Request 进入 session send queue 也不是一个隐含的无限等待点。标准 request enqueue 在 send queue 满时会本地 `ResourceExhausted(SendQueueCapacity)`；deadline-bearing 调用对 emission/flush 的等待受原 deadline 约束，但已经入队的 Request 不会因此从物理队列撤回。

服务端收到带 TimeBudget 的请求后，admission queue 也受该调用 budget/cancellation 约束。Client 自己的绝对 deadline 同时继续运行，所以网络发送、传输和响应等待不会因为跨进程 TimeBudget 重新开始而延长 caller 的总预算。

### 1.3 `ConnectAsync`、dial、handshake、readiness 不属于 RPC deadline

RPC deadline 只在 RPC logical call 创建时出现。因此下面这些**此前的启动/连接阶段不会被后续 RPC timeout 追溯计费**：

- `ConnectAsync`；
- transport dial；
- protocol/TLS handshake；
- `WaitForReadinessAsync`。

调用 `ConnectAsync` 前令牌已经取消时，客户端直接返回携带原令牌的取消结果，不启动或加入拨号。拨号开始之后，调用方取消只结束自己的等待，客户端持有的共享连接操作继续运行。`WaitForReadinessAsync` 的 token 取消 readiness wait；SharpLink RPC handshake 由独立的 `SharpLinkProtocolOptions.HandshakeTimeout` 约束，启用 TLS 的 transport 还可能有独立的 TLS handshake timeout。transport dial 服从 transport/client lifecycle 的取消机制，而不是某个尚未创建的 RPC deadline。

应用当然可以用同一个外部 `CancellationToken` 或更高层 orchestrator 同时限制“启动 + readiness + RPC”的总时间，但那是应用级 budget，不会把 SharpLink 的 RPC deadline 改造成 connect timeout。

连接就绪前为满足声明执行的补充 Bind 属于协议握手时限。调用前主动执行的 `WaitForContractsReadyAsync`、`PrepareAsync` 有各自传入的等待时限。相反，**由 RPC 本身触发的按需绑定占用该调用剩余时间**。多个调用共享准备操作时，某个等待者取消或到期不会给其他调用重置期限，也不会单独取消底层共享操作。

### 1.4 TimeBudget 采样、入队与 emission

构造 Request 帧时从原 logical deadline 采样剩余 `TimeBudget`。帧准备完成后，pending publication gate 在入队前再次检查同一个绝对 deadline；没有 pending entry 的普通 OneWay 也在入队前检查。若 deadline 在此时已到期，Request 不得入队，也不会为这个未发布的 Request 发送 Cancel。

SendPump 按已接收的帧原样发送，不在 transport emission 重采样或改写 `TimeBudget`。因此，序列化、压缩和本地排队耗时不会再从已经写入帧的 budget 中扣除；Server 收到后按该 duration 建立自己的本地 deadline，Client 的原 deadline 则独立继续运行。

已经成功入队的 Request 可能在调用本地到期后仍到达对端。调用的 deadline 负责本地终态和取消，deadline-bearing 调用对 emission/flush 的等待也受原 deadline 约束；取消等待不等于撤回已入队字节，也不能证明 Server 未执行。

### 1.5 terminal precedence

不要依赖“多个终止条件完全同时发生”时的未承诺调度顺序。可以依赖的是：

- caller `CancellationToken` 被取消时，调用以 `OperationCanceledException` 结束，并且 cancellation 不进入 retry；
- deadline 获胜时以 `SharpLinkException` + `SharpLinkErrorCode.DeadlineExceeded` 结束；绝对 deadline 已经过期后到达的 late response 不能把调用复活成成功；
- client stop/drain 导致的 client-owned wait 在 caller cancellation 未先获胜时以 `ConnectionClosed` 等生命周期错误结束；shutdown 不会延长已有 deadline；
- retry/backoff 每个 progress boundary 都重新检查原 deadline，因此不存在“最后一次 retry 获得完整新 timeout”的行为。

## 2. `ConnectAsync` 与 readiness 不是同一件事

`ConnectAsync` 建立的是 client 的 topology-specific connectivity boundary，不是 topology-wide readiness barrier。

- 单 endpoint client：初始 connect 成功意味着配置的 `MinConnections` 已建立并可以发布 Ready。
- static multi-endpoint / dynamic resolver client：`ConnectAsync` 启动或加入该 topology 的 connectivity lifecycle；它不会等待每个目标 endpoint 都 Ready。Dynamic resolver 的已接受空 snapshot 也不会被解释成“等待所有未来 endpoint Ready”。
- 业务启动必须要求至少 N 个 Ready endpoint 时，使用 `WaitForReadinessAsync(N, token)`。它会先启动/加入 `ConnectAsync`，然后等待 readiness snapshot 满足 `State == Ready`、至少一个 Ready connection、并且 `ReadyEndpoints >= N`。
- `GetReadinessSnapshot()` 是 level-triggered 观察，不是 lease。它在读取后可以立即因为断连、resolver 更新或 drain 失效。
- `WaitForReadinessAsync` 不会提高连接池目标或创造额外容量；它只等待现有 topology/convergence policy 达到条件。Dynamic resolver 可以跨当前空/较小 snapshot 等待未来 topology 更新。

因此 code review 中不要把 `await ConnectAsync()` 改写成“所有 endpoints 已可接流量”，也不要把 readiness wait 当成永久稳定性保证。

### 契约可用性与双向权限

- `RequireContract<T>()` 使契约绑定成为每条物理连接进入 Ready 的条件。认证通过后，必需契约缺失或不兼容会导致 `FailedPrecondition`。可选的 `RegisterContract<T>()` 允许远端暂缺该服务。需要主动等待一组契约时，使用 `WaitForContractsReadyAsync(contracts, timeout, token)`。
- 握手只捎带满足[条数和双向字节预算](limits-and-tuning.md#握手绑定预算)的声明前缀。其余前向声明在协商后、Ready 前按需发送 Bind。双方协商 `BootstrapBindWindow` 时可在[握手补绑窗口](protocol-v3.md#握手补绑窗口)内连续发送。握手中取得的授权只在对应物理会话和方向有效。
- [Peer RPC](rfc/4.0/RFC-002-peer-rpc.md) 要求两端协商。监听端启用 `EnablePeerRpc()`，拨号端通过服务端包的 `AddService<TContract>(instance)` 主动公开回调。反向调用使用独立的认证、服务清单、路由、准入与拦截设置。正向 Ready 不证明反向服务已经可用。
- 监听端从 `server.Peers` 查找 `IPeerSession` 后用 `peer.GetProxy<T>()` 发起调用。按 `SessionId` 指向一条物理连接，按 `PeerId` 在同一认证主体的活跃连接中选择。断线后重新查找，旧代理不会自动迁移。

## 3. `[OneWay]` 成功到底承诺什么

OneWay 没有 response frame，因此不存在“远端业务成功”这一客户端可观察结果。

当前本地成功边界分两种：

- **普通、无 deadline 的非 streaming OneWay**：调用成功表示 Request 已被本地 `RpcSession` 的 SendPump 接收/入队。若本地 send queue 满，会立即得到本地 `ResourceExhausted`。返回成功时数据可能尚未完成 transport flush。
- **带 deadline 的 OneWay**：客户端会观察该 Request 所在 batch 的本地 emission；只有 `PipeWriter.FlushAsync` 成功后该发送阶段才成功，等待受原 deadline 约束。deadline 获胜时本地以 `DeadlineExceeded` 结束，但已入队的 Request 仍可能继续发出，随后发送的 Cancel 不保证阻止远端执行。

这两种成功都**不表示**：

- server 已收到 Request；
- server admission 已接受；
- handler 已开始或完成；
- 业务状态已经提交。

服务端 OneWay 在 admission overload 下还可能按配置直接丢弃；客户端因为没有 response 无法从返回值判断这一结果。

带 client stream 的 OneWay 还需要完成本地 stream producer 生命周期。无 deadline 时，初始 Request 被本地 SendPump 接收/入队后即可启动 producer；有 deadline 时，还先等待该 Request 的本地 emission/flush。pending cancellation/deadline 可以抑制尚未启动的 producer。这里没有逐请求的远端接受确认。

如果业务必须确认“远端 handler 已成功完成”或“副作用已经提交”，应使用有响应的 RPC，或在应用协议中设计明确 acknowledgement / idempotency mechanism，而不是把 `await OneWay` 当成远端确认。

## 4. 准备、换代与重连

内建客户端的 `GetProxy<T>()` 相当于 `CreateProxy<T>().Service`。代理创建只捕获本地注册和选项。调用优先复用已有路由，缺少可用路由时，默认在真正需要远端派发时绑定。流式输出可延迟到第一次读取。拦截器直接短路不会启动该调用的远端绑定或请求流生产者。按需绑定需要可用连接，不代替连接启动流程。

- 需要预热时，对 `CreateProxy<T>()` 的结果调用有时限的 `PrepareAsync`。默认选择一条物理连接，`BalancePreparedEndpoints` 选择一组已准备连接。相同本地注册和选择模式可以共享准备结果，代理的请求元数据仍各自独立。
- `RequireExplicitPreparation = true` 禁止该代理自行补做绑定。远端调用缺少可用路由时以 `Unavailable` 失败。这个选项会将该注册从后续隐式握手声明中排除，已有共享授权和显式声明仍保留。它与要求连接就绪前必须绑定的 `RequireContract<T>()` 作用不同。
- 同一准备操作的并发调用可以共享绑定。普通代理的不同准备操作在同一会话上串行使用 Bind 控制槽。当前内建客户端最多允许 64 个等待准备的调用，一个均衡集合最多含 64 条连接。超出限制可返回 `ResourceExhausted`，已准备的方法仍可并发调用。
- 每个服务方向的会话绑定表上限为 1,024 个槽，活动方法路由总数默认上限为 65,536。服务端可用 `MaxMethodRoutesPerConnection` 提高至 16,777,215，单份绑定回执仍最多包含 65,536 条路由。排空中的绑定仍占槽。仅在客户端卸载契约不会立即归还远端绑定，协调换代可能仍需识别来源。绑定槽已满、方法路由超限或独立绑定帧超出载荷或发送队列限制时，正常准备报告 `ResourceExhausted` 和 `SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity`，已有可用绑定不受影响。配额耗尽时可在退役绑定排空后重新准备，或使用新的物理连接。绑定帧过大时应检查[帧上限、发送队列容量及契约方法数](limits-and-tuning.md#握手绑定预算)。

### 4.1 Multi-cluster child replacement

Coordinator 的 `ReplaceClusterAsync` 先把 candidate child connect/validate 到可发布状态，再原子切换 slot，最后排空旧 child。

- 切换之后，重新 `CreateProxy<T>()` 以选中新 child，在新代理上调用 `Service`，也可事先用 `PrepareAsync` 预热。
- 切换之前已取得的代理仍绑定旧 child。已开始的调用按旧 child 的排空和取消规则完成或失败；旧 child 停止后，旧代理的新调用会被拒绝，不转发到新 child。

### 4.2 Server-side dynamic service/module generation replacement

服务端发布新代后，旧路由仍只标识原目标。客户端使用新代需要该物理会话上的新授权。

- `ReplaceAssemblyCoordinatedAsync` 替换整个程序集注册组。参与者须包含该组仍有打开绑定的所有支持协调的连接，即使它只绑定了同组另一个服务。已激活连接可在原连接准备同组其他代理；发布后未激活的跟随连接必须先换为新的物理连接，才能准备该组的新代。独立注册组不受影响。
- 已取得执行租约的调用保持原注册、服务和 Codec，直到物理退出；旧代完成排空后才可回收。
- 旧路由退役后，通过它发出的新调用不会被转到新代。本地契约注册未变时，可在满足上述连接条件后用同一代理执行 `PrepareAsync`；如果重建了客户端，需在新客户端创建代理。客户端 `Resumed` 才表示已恢复调用，服务端 `ActivationSent` 不等于这一步已完成。
- 普通注销和替换时，在准入队列里等待只保留原 registration 的身份，不等于持有执行租约，也不会阻止旧模块卸载。排队时若原注册退役，有响应的调用以 `Unavailable` 拒绝；OneWay 不执行 handler，并按原请求形态排空。即使两代契约相同，也不混用旧调用的取消令牌和新代的服务或 Codec。

如果替换的是 **客户端可卸载契约程序集**，旧代理、类型和 Codec 仍属于旧 AssemblyLoadContext。用新一代的契约类型创建并准备新代理，并释放对旧对象的强引用，才能让旧 ALC 回收。双端操作见[在现有连接上协调服务换代](coordinated-version-change.md)；历史恢复示例见 [3.0 迁移](rpc-channel-3.0-migration.md#换代中断后先查清单再重试)。

同连接灰度通过 `StageCanaryAsync` 和客户端逐连接的 `PrepareCanaryAsync` 单独建立候选路由。两代并存时，改变选择权重或调用 `RollbackToPrimary()` 只影响之后的选择。选择参加灰度时，也允许主代撤回后由本地已绑定的候选代接管。晋升或撤销候选时，尚未取得发送队列准入的调用可改用同一连接保留的授权，沿用请求 ID 和已编码的载荷，无需开启重试。已经入队的调用和流仍归原路由，切换不会重放请求。

4.1 服务端收到释放通知时，若同一连接仍持有同一契约的另一代灰度授权，已借用旧授权的请求可以在旧代继续等待准入。同一服务刷新授权时，新授权需覆盖旧授权的全部方法。晋升或撤销返回时，这些请求可能仍在排队。

对灰度双代中要退出的程序集调用 `UnregisterAssemblyAsync` 并指定正的宽限期。服务器立即停止旧代的新绑定和新借用。无论释放通知刚刚处理还是仍在传输，服务器都会在同一宽限期内等待已借用旧授权的请求和正在执行的调用。到期后，排队请求不再具备执行资格，执行中的调用收到取消请求。队列本身不持有模块执行租约。普通注销、普通替换和零宽限期仍会立即关闭旧代准入。详见[迁移步骤](migration.md#在-4x-内灰度替换动态服务)。方法签名兼容性、回滚和退出边界见 [RFC-003](rfc/4.0/RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)。

### 4.3 Dynamic endpoint topology / selection policy

解析器更新、扩池或重连后，按需绑定的均衡代理可以立即选用新连接上与当前静态契约、程序集指纹匹配的握手授权。即使原连接仍有可用路由，也无需另发 Bind。严格代理和已成功手动执行过 `PrepareAsync` 的代理继续使用共享的准备快照。新连接就绪本身不会扩大这个快照。

若同时启用 `BalancePreparedEndpoints` 和 `AutoPrepareNewConnections`，首次准备成功后，客户端会为该本地契约注册[自动准备新连接](resilience.md#自动准备新连接)。后台准备只在整组校验成功后发布结果。显式准备加入已有准备任务后，仍需在原截止时间内覆盖本次快照中的所有连接才能成功。准备期间或失败后，已有健康路由仍可调用。

版本协调只能在同一物理会话恢复已有代理的获准路由，不会迁移固定绑定或扩充连接组。选择策略只在该调用的已准备候选内生效，已经选中的 attempt 不会中途换连接。

## 5. Retry 的公开边界

Retry 默认关闭。即使启用，也只有同时满足以下条件的调用才进入 retry pipeline：

1. RPC shape 是 Unary；
2. method 标注 `[Idempotent]`。

OneWay、ClientStreaming、ServerStreaming、DuplexStreaming 都不 retry。自定义 `ISharpLinkRetryPolicy` 可以改变**符合资格的 Unary**对失败的决策，但不能把非幂等调用或 Streaming/OneWay 变成可 retry 调用。

默认 retryable error 是 `Unavailable` 和 `ConnectionClosed`。`MaxAttempts` 是**总 attempts 数，包含首次**。

每次逻辑调用开始时捕获重试策略、期限和拦截器快照。已有路由时同时捕获选择范围。需要按需绑定时在进入重试循环前取得该范围，绑定失败不计作一次业务尝试。客户端整次调用拦截器不随物理尝试重复进入。每次 retry：

- 可在捕获的已准备连接组内重新选路；单连接绑定不能通过 retry 扩成连接组，已失效的路由也不会由 retry 重新绑定；
- 使用原 logical call 的剩余 deadline；
- delay 取 policy/backoff 与 endpoint admission `RetryAfter` 中需要等待的边界；
- delay 前后都检查 caller cancellation、client shutdown 和 deadline；
- deadline 一旦耗尽即以 `DeadlineExceeded` 终止，不再开始下一个 attempt。

因此不要把 retry 配置理解成 `MaxAttempts × RequestTimeout`。总时间预算始终是一个 logical deadline。

更重要的是：**Client 看到 timeout、connection loss 或 response 丢失，不证明 Server 没有执行过该 Request。** Request 可能已经到达 Server，handler 甚至可能已经提交副作用，只是 Client 没有观察到成功 response。因此：

- `[Idempotent]` 是“业务允许重复执行”的声明，不是“上一 attempt 一定没执行”的证明；
- automatic retry 只应启用于确实可安全重复的操作；
- 对非天然幂等的写操作，应使用业务 idempotency key、去重/事务设计或显式 recovery protocol，而不是依赖 disconnect/timeout 来判断“可以安全重发”。

## 6. 容易混淆的相邻边界

### `ResourceExhausted`：先看 `DetailCode`

同一个顶层 `SharpLinkErrorCode.ResourceExhausted` 可以来自不同层。公开的 `SharpLinkErrorDetails.ResourceExhausted.*` 提供稳定 machine-readable detail code。例如：

- 准备受绑定槽、路由数、帧大小或发送队列容量限制时检查 `PreparedBindingCapacity`；
- client-local `PendingRequestCapacity`：pending table 已满；
- client-local `SendQueueCapacity`：session send queue 已满；
- server-side `ServerCallCapacity` / `PerConnectionCallCapacity` / `AdmissionQueue` / `AdmissionRate` 等：远端容量或 admission rejection。

不要仅靠错误 message 文本判断来源；review/metrics 应优先看 `Code + DetailCode`。

### Streaming startup、acknowledgement 与 lifetime

Streaming 不自动获得 Unary 的 client fallback timeout。方法超时或继承的父期限约束**整个 logical stream call**，不会在 request startup 完成、第一次 `MoveNextAsync` 或 producer 启动后重置。已开始的 stream 也不会因为 reconnect/retry 跨连接迁移。

ClientStreaming、Duplex 和带输入的 OneWay 在 Request 达到本地发送边界后就可以开始生产，不等逐请求确认。原待完成请求拥有启动决定；取消或 deadline 先终结请求时，不再启动生产者。服务端仍独立准入，准入前不向业务交付输入。

对 ServerStreaming / Duplex，输出端的初始 `Response` 不是整个 stream 的成功终态；正常终止由 `StreamComplete` 驱动。不要把输入获准或输出已开始理解为所有数据已处理完毕。

### Shutdown / drain 与 cancellation

Server 的 graceful `StopAsync(gracefulTimeout)` 会关闭新 call admission，并给已经开始的调用一个受 `gracefulTimeout` 限制的排空窗口；这个窗口不是新的 RPC deadline，已有 caller cancellation/deadline 仍继续生效。

Client `StopAsync` 是不同语义：它停止 reconnect、拒绝新调用、失败 pending work 并释放 client-owned resources；不要把它理解成“等待所有 in-flight RPC 自然完成”的 server-style graceful drain。无论哪一侧 shutdown，都不能把已经 terminal 的 call 恢复成成功。

## 7. Implementation and test evidence

重要语义都有现有自动化证据；修改这些边界时应同时检查对应测试：

| Semantic | Evidence |
| --- | --- |
| logical deadline 不重置、stream deadline | `test/SharpLink.UnitTests/Client/SharpLinkClientLogicalDeadlineTests.cs`, `ClientStreamProducerDeadlineTests.cs` |
| 握手捎带与首次调用绑定 | [声明和认证预算](../test/SharpLink.IntegrationTests/ProtocolV3HandshakeBindingTests.cs)、[并发等待、输出流和预热](../test/SharpLink.IntegrationTests/DynamicEndpointIntegrationTests.OnDemandBinding.cs) |
| 反向身份、重入及双向排空 | [Peer RPC 集成](../test/SharpLink.IntegrationTests/PeerRpcIntegrationTests.cs) |
| TimeBudget 在构帧时采样、入队前拒绝已到期 Request、入队后 deadline 结束本地等待而不撤回帧 | `SharpLinkClientTimeBudgetTests.cs`, `SharpLinkClientDeadlinePublicationTests.cs`, `SharpLinkClientTimedUnaryEmissionTests.cs`, `SharpLinkClientOneWayTimeBudgetTests.cs` |
| timeout/cancellation | `SharpLinkClientCallOptionsTests.cs`, `SharpLinkClientTimeoutTests.cs`, `SharpLinkClientCancellationTests.cs` |
| connect / readiness snapshot / wait | `SharpLinkClientLifecycleStartStopTests.cs`, `SharpLinkClientReadinessStateTests.cs`, `SharpLinkClientReadinessWaitTests.cs`, `SharpLinkClientReadinessPublicationTests.cs` |
| retry eligibility、endpoint reselection、deadline | `SharpLinkClientRetryBehaviorTests.cs`, `SharpLinkClientRetryDeadlineTests.cs`, `SharpLinkClientRuntimeRetryPolicyTests.cs` |
| multi-cluster replace / rollback / proxy binding | `SharpLinkMultiClusterMutationTests.cs`, `SharpLinkMultiClusterMutationConcurrencyTests.cs`, `RuntimeMultiClusterIntegrationTests.cs` |
| dynamic module generation replacement / drain / unload | `test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.cs` |
| runtime endpoint policy 与 attempt capture | `EndpointSelectionRuntimeInteractionTests.cs`, `EndpointSelectionRuntimeTests.cs` |
| 已准备路由、双端协调与输入启动边界 | `RuntimeAssemblyIntegrationTests.NStudyTwoWaySite.cs`, `PreAdmissionStreamActivationRaceIntegrationTests.cs` |

可运行示例：`demo/Timeout`, `demo/Cancel`, `demo/Oneway`, `demo/Resilience`, `demo/MultiCluster`。

更完整的主题文档见 [调用、流式与取消](calls-and-streaming.md)、[服务发现与韧性](resilience.md)、[Server admission](admission-control.md) 和 [多集群与动态模块](dynamic-modules-and-multicluster.md)。
