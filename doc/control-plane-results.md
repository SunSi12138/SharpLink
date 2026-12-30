# Control-plane result and exception contract

本文固定 SharpLink 公开 control-plane API 在“返回结构化结果”和“抛异常”之间的边界。目标是让 orchestration、健康探测和动态配置代码不需要依赖异常消息做正常分支，同时保留参数、配置和内部故障的异常语义。

## Review rule

| 情况 | 公开契约 | 典型示例 |
| --- | --- | --- |
| 预期运行时拒绝或状态竞争 | structured result / `Try...` | cluster 已存在、cluster 不存在、route 冲突、合法 cluster 在查询前被并发移除 |
| 参数或配置错误 | exception | default/非法 `SharpLinkClusterKey`、非法 timeout、无效 builder 配置 |
| caller cancellation | `OperationCanceledException` | 调用方取消等待或 mutation |
| 内部 invariant / 非预期运行时故障 | exception | 实现 bug、资源清理异常、未预期 transport/runtime failure |

结构化结果必须提供稳定的 typed code/status；调用方不应解析异常消息或日志文本来判断 expected runtime outcome。反过来，也不要求把所有异常都转换为 result：programmer error、invalid configuration、cancellation 和 invariant failure 继续保持异常语义。

## Multi-cluster mutations

`AddClusterAsync`、`ReplaceClusterAsync` 和 `RemoveClusterAsync` 使用 operation-specific structured result 表达预期拒绝和 publication/cleanup outcome。调用方应根据 `Succeeded`、failure code 以及 publication/cleanup 字段分支，而不是捕获 `InvalidOperationException` 再解析消息。

外部多集群实现通过 `SharpLink.Client.ISharpLinkMultiClusterMutationControl` 独立选择这组能力。扩展方法依次校验公共参数、检查预取消、再判断支持情况；不支持时各操作返回 `UnsupportedByImplementation`，不创建或配置候选 builder。内建与外部能力分别用同一调用口径：先准备子运行时默认，再各调用一次用户 child/slot configure。配置失败、类型化拒绝或 provider 失败后，扩展方法负责释放尚未构建的资源；能力实现只在操作完成前借用 builder，构建后自行负责尚未发布的子运行时，发布后由协调器持有。Replacement 的 `Published=true` 与 `ReferencesReleased=false` 可同时成立；发布后的 caller cancellation 只取消当前等待，不撤销发布也不提前释放旧 owner。

Mutation result 只描述该 control-plane operation 的结果，不承诺远端 cluster 已 Ready。需要远端可用性时仍应显式使用 readiness API。

## Cluster status query

用一次 `TryGetClusterStatus` 查询同一个子客户端的连接状态和就绪状态。显式 `ConnectAsync()` 可以建立连接，此时 `RuntimeState` 为 `Ready`。如果本地运行时尚未启动，`Readiness` 仍为 `NotReady`。

```csharp
if (client.TryGetClusterStatus("orders", out var status))
{
    Console.WriteLine($"Connectivity {status.RuntimeState}, readiness {status.Readiness}");
}
```

合法的键在查询时不存在、已移除或协调器已完成清理时，方法返回 `false`，输出为默认值。默认键或非法键抛出 `ArgumentException`。自定义实现也应区分这两类情况。

内建协调器只查一次当前发布的槽位。并发替换不会让同一结果混入两个子客户端的数据。两个状态分别读取，查询不会阻止后续替换、移除或关闭。返回的值可以保留，实际调用仍需处理状态变化。

## Runtime configuration updates

4.0 的 Client 和 Server 策略更新返回 `SharpLinkRuntimeConfigurationUpdateResult`。原先使用 Try 前缀的策略更新、启用、停用和响应压缩偏好设置方法去掉该前缀。整链替换保留 `TryReplaceInterceptors`。原先调用同名抛异常入口的代码需要检查返回值，避免漏掉拒绝。压缩策略和偏好设置方法移至 `SharpLink.Client` 和 `SharpLink.Server` 扩展。异步设置响应压缩偏好时，先等待 `ValueTask` 再读取结果。

```csharp
var result = client.UpdateRequestTimeout(TimeSpan.FromSeconds(2));
if (!result.Succeeded)
{
    Console.Error.WriteLine($"Configuration rejected ({result.FailureCode}) {result.Message}");
    return;
}
```

稳定 failure code 包括：

- `LifecycleClosed`：draining、Stop/Dispose 已封口或 terminal lifecycle 不再允许 publication；
- `ModeConflict`：互斥 runtime mode 阻止更新，例如 custom endpoint admission 与 built-in circuit breaker；
- `PublicationConflict`：候选生成期间 publication 已发生并发变化；
- `UnsupportedByImplementation`：custom `ISharpLinkClient` / `ISharpLinkServer` 未提供 built-in structured runtime update capability；
- `CandidateRejected`：合法候选被 runtime policy 拒绝且没有 publication。

无效参数和配置、应用回调或 provider 抛出的异常、调用方取消、代次耗尽、内部不变量破坏以及致命运行时故障仍通过异常传播。

运行时先完整构建并校验候选配置，再原子发布不可变快照。拒绝时不发布局部结果，也不推进代次。已开始的调用、尝试、消息或会话继续使用各自捕获的代次。Stop 或 Dispose 封口后拒绝新发布。

本节策略更新扩展在缺少相应能力时返回 `UnsupportedByImplementation`。第三方实现应通过对应的公开能力接口提供在线更新。快照读取和专用版本协调接口有各自的支持性检查。

### Live replacement of the original interceptor chain

客户端和服务端共用 `ISharpLinkInterceptorReplacementControl`，位于 `SharpLink.Abstractions.Capabilities`。对应的 `TryReplaceInterceptors(IEnumerable<ISharpLinkInterceptor>)` 扩展接收整条新链，逐项按 `Around` 注册。发布成功会覆盖该实例上所有旧注册，包括请求、响应、逐消息及已停用的项。空序列清空整链。要保留其他项，请按 ID 编辑注册表。

空引用是参数错误。缺少替换能力时返回 `UnsupportedByImplementation`，不会枚举序列。内建实现先在生命周期锁外枚举、校验并复制候选。空元素或枚举异常会中止本次替换。发布时遇到生命周期封口返回 `LifecycleClosed`。Client 首次显式连接失败且仍处于 `Created` 时拒绝替换，已经 `Running` 后的瞬态重连故障不单独导致拒绝。已捕获的调用继续使用旧链，旧对象由应用负责释放。

### Discovery of the existing typed interceptor registry

使用 `client is ISharpLinkTypedInterceptorRegistryProvider provider` 检查运行时是否提供注册表。客户端和服务端均通过 `provider.TypedInterceptors` 访问各自已有的注册表。第三方实现可以独立提供整链替换或注册表访问能力，装饰器可转发底层运行时的同一个注册表。

内建注册表在发布时检查所属运行时的生命周期。关闭后仍可读取 `GetSnapshot()`，写入会抛出 `InvalidOperationException`，即使调用方早已持有注册表引用。`Replace(registrations)` 能原子发布多种注册，并重新分配 ID。`Replace(id, registration)` 保留原 ID、位置和启用状态。按 ID 编辑时应处理目标已移除而返回 `false` 的情况。详见[在线修改与并发语义](runtime-interceptors.md)。

### Live session flush policy

Client 和 Server 共用 `SharpLink.Runtime.ISharpLinkRpcSessionFlushControl`。读取时先用 `endpoint is ISharpLinkRpcSessionFlushControl flush` 判断端点是否支持该能力，再调用 `flush.GetRpcSessionFlushPolicySnapshot()`。接口和快照均来自两端依赖的 Runtime 包。

持有 `ISharpLinkClient` 或 `ISharpLinkServer` 时，可直接调用 `UpdateRpcSessionFlushPolicy` 扩展方法。第三方实现可以省略这项能力，此时合法的更新返回 `UnsupportedByImplementation`。

size 和 latency 必须为正。同一组配置不推进代次，封口后的拒绝也不改变快照。Client 正在重连时，只要本地生命周期仍为 Running，就可以继续发布配置。

### Live telemetry detail policy

Client 和 Server 共用 `SharpLink.Abstractions.Capabilities.ISharpLinkTelemetryDetailControl`。用 `endpoint is ISharpLinkTelemetryDetailControl telemetry` 判断端点是否支持，支持时调用 `telemetry.GetTelemetryDetailPolicySnapshot()` 读取当前代次和模式。

写入时调用 `UpdateTelemetryDetailPolicy(mode)` 扩展方法。无效的 mode 在检查能力前抛出参数异常。未实现该能力时，合法的更新返回 `UnsupportedByImplementation`。Client 在生命周期封口后拒绝写入。

Server 也使用生命周期边界：Stop 封口前成功提交完整代次，封口后返回 `LifecycleClosed` 而不改快照。相同模式不推进代次。已开始调用的 telemetry 捕获点、事件字段与基本模式的行为不变，普通 RPC 照常读已发布快照，不拿控制面锁。

### Live active-RPC capacity

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkServerCallCapacityControl` 只管理同时活跃的 RPC：每连接和全服务端两项上限作为一个不可变值原子更新。它不要求实现握手/连接 admission 或业务 admission policy。使用既有 `UpdateCallCapacity(perConnection, perServer)` 扩展时，先校验参数范围，未实现能力的合法请求返回 `UnsupportedByImplementation`。降低上限不会取消已经获准的调用。Stop 封口后，拒绝更新会保留两项上限。

### Live connection and handshake admission

`SharpLink.Abstractions.Capabilities.ISharpLinkServerConnectionAdmissionControl` 是独立可选能力，不要求实现 active-RPC 容量或业务 admission。已有的 `UpdateConnectionAdmission(configure)` 先检查参数和能力；不支持时不运行 configure，支持时在生命周期锁外只运行一次，并把校验后的完整目标对交给能力。回调异常照常传播。Configure 未指定握手上限时按原有默认值向连接上限收敛；直接传 0 时沿用只受连接上限约束的语义。

正常 Stop 的封口继续拒绝后续发布；内建实现也使 terminal Faulted 和发布串行，避免终止后还推进旧候选。更新目标不关闭或取消已有连接/握手，accept 与 handshake 仍使用原有原子读取和 lease 归还点。

### Live business admission

可选的 `SharpLink.Server.ISharpLinkServerAdmissionControl` 负责整份业务 admission policy 的启用、替换和停用，独立于连接、握手和 active-RPC 硬容量。原有 `EnableAdmissionControl`、`UpdateAdmissionControl` 和 `DisableAdmissionControl` 扩展通过该能力分派，不再要求 concrete Server。空 configure 是参数错误；未支持能力时返回 `UnsupportedByImplementation`，不会执行 configure。内建 Update 先确认已启用且未封口；Enable 与 Update 都在 registry 锁外执行 configure，配置校验和 configure 自身的异常仍会传播。

更新只在捕获的启用代次仍然是当前代次时发布。更新遇到停用返回 `ModeConflict`，被另一启用代次取代返回 `PublicationConflict`；重复停用成功，重复启用冲突。正常 Stop 已封口时不允许写入：若 configure 执行期间 kernel 已封口，返回 `LifecycleClosed` 而不创建候选；若关闭发生在绑定或注册中，只处理 kernel 自身的关闭并回收未发布绑定；若候选已建，则在现有发布门拒绝并回收候选。已开始的 RPC 仍持原代次，未来捕获才观察到变更。

### Live client request-timeout fallback

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientRequestTimeoutControl` 同时提供快照、`UpdateRequestTimeout` 和 `DisableRequestTimeout`。扩展方法先做公共参数检查，再返回 `UnsupportedByImplementation` 或调用相应能力。已建立连接的临时故障不影响更新。Stop 封口后拒绝更新，保留当前代次。

这里改的是未来 logical RPC 的客户端默认超时，方法超时或继承期限依然可以优先，已捕获的调用、拦截器恢复、重试和流不会被重新计算。显式设置与自动推荐来源仍有区别；重复同一完整策略是无变更。

### Live client logical RPC retries

通过可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientRetryControl` 可以读取策略快照、更新策略或调用 `DisableRetry()` 停用重试。4.1 起，方法名决定采用哪种策略，即使同一对象同时实现 `ISharpLinkRetryOptions` 和 `ISharpLinkRetryPolicy` 也无需转换类型。

- `UpdateRetry(options)` 用传入的参数发布内置策略，替换当前策略。
- `UpdateRetryPolicy(policy)` 发布自定义策略，默认最多尝试 3 次，包含首次调用。
- `UpdateRetryPolicy(policy, limits)` 用 `limits.MaxAttempts` 限制自定义策略的总尝试次数。显式传入 `null` 会抛出 `ArgumentNullException`。每次重试的延迟由自定义策略决定。

扩展方法先检查空引用。客户端未提供该能力时返回 `UnsupportedByImplementation`，不会读取调用方的配置属性。支持时，扩展方法只读取一次 `options` 或 `limits` 的每个属性，校验后将不可变快照传给能力接口。无效配置或属性 getter 抛出的异常照常传播。运行时保留自定义策略对象的引用，发布时不调用它。

真正生命周期封口后返回 `LifecycleClosed`，瞬态连接 Faulted 不是单独的封口。设置相同完整配置或重复停用不推进代次；禁用是已支持能力的一种状态，不是“不支持”。只有后续符合条件的幂等 Unary 才捕获新代次，已开始的逻辑 RPC（即使挂起在拦截器或 retry delay 中）仍使用原策略与限额。既有默认重试边界、等待和取消语义不变。

### Live client heartbeat

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientHeartbeatControl` 提供完整快照、`UpdateHeartbeat` 两值更新和 `UpdateHeartbeatInterval` / `UpdateHeartbeatTimeout` 单值更新。扩展方法在检查能力前校验 client 非空、正值与完整 pair 的 `timeout > interval`；仅传一个值时，不在扩展上读取快照，内建实现等到同一发布锁内读取另一值并完成交叉校验，避免两个并发单值更新互相覆盖。若已封口，正值单值更新先返回 `LifecycleClosed`；未提供能力的合法请求返回 `UnsupportedByImplementation`。

瞬态连接 Faulted 不会在 Client 生命周期仍开放时单独拒绝。相同完整配置不推进 generation 也不唤醒。真正变更在锁外唤醒旧等待，沿用最后 Ping 的调度锚和既有 peer-activity age，不从更新时间重新计时，Stop 也不创建新等待。

### Live client connection-pool sizing

`SharpLink.Client.ISharpLinkClientConnectionPoolSizingControl` 是拥有连接池的 Client 可选能力；可通过该能力的 `GetConnectionPoolSizingSnapshot()` 读取固定池或端点集群的限额与代次。两种更新均在检查能力前校验数值形状。未支持返回 `UnsupportedByImplementation`，选错当前池类型返回 `ModeConflict`，已封口返回 `LifecycleClosed`。内建集群的上限低于既有 Ready 目标仍是非法配置异常；同值不推进代次。固定池使用 `UpdateFixedConnectionPoolSizing`，集群使用 `UpdateClusterConnectionPoolSizing`。

发布和版本仍用原来的锁与完整限额更新。固定池下增加最小值仍由既有重连机制补齐，不发起新的后台所有者；缩容使用原有收敛流程，剩余活动调用不会被临时截断。这项能力不改变 endpoint selector 或 Request 选择。

### Live client endpoint selection

`SharpLink.Client.ISharpLinkClientEndpointSelectionControl` 提供 `TryGetEndpointSelectionPolicySnapshot`、`UpdateLoadBalancing` 与 `UpdateEndpointSelector`。没有相应能力或当前为固定端点时，`TryGetEndpointSelectionPolicySnapshot` 扩展方法返回 `false`，输出默认值。合法写请求在缺能力、当前拓扑不适用、生命周期已封口时分别得到 `UnsupportedByImplementation`、`ModeConflict`、`LifecycleClosed`，非法枚举或空 selector 抛参数异常。

生命周期封口优先于拓扑模式冲突。更新只影响后续物理尝试捕获的策略。发布时不会执行用户 selector、重建拓扑或重拨健康连接。

### Live client reconnect timing

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientReconnectControl` 提供只读策略与 `UpdateReconnectPolicy(policy)`。扩展方法先检查 client/policy 非空，再分派到能力；未支持返回 `UnsupportedByImplementation`。策略是构造时已验证的不可变值；同值成功但不替换、不唤醒等待。内建 Client 封口后返回 `LifecycleClosed`，仍能读取最后一次策略。若 Client 仍处于 Running，重连期间的暂态连接故障不影响发布。

成功更新仅唤醒已挂起的重连延时，不取消正在拨号的连接，也不发起首次 Connect。正在拨号的重连在返回后按最新完整策略结算，原退避位置、失败连续次数和 Ready 计时历史保留。逻辑 RPC 重试和 heartbeat 调度不变。

### Live client endpoint admission and circuit breaker

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientEndpointAdmissionControl` 和 `ISharpLinkClientCircuitBreakerControl` 分别提供快照、`Update...` 和 `Disable...`。实现自定义准入并不要求实现熔断器（反之亦然）；扩展方法先校验空引用，缺失能力返回 `UnsupportedByImplementation`。为配置熔断器，支持时只读取应用 options 的五个属性各一次，校验后把不可变值传给能力；无效值和用户 getter 异常照常传播。缺失能力时不会调用 options getter。

内建 Client 的两组操作使用同一个发布锁和 generation：两种模式互斥，必须用匹配的入口停用当前模式再启用另一种，否则返回 `ModeConflict`；同一对象的自定义策略、等值熔断配置或停用已停用模式不推进代次。Stop 封口后返回 `LifecycleClosed`，保持最后快照；连接上的瞬态 Faulted 本身不封锁仍开放的本地生命周期。

自定义策略不在发布时执行。已开始的 attempt 继续与自己捕获的 admission owner 结算；更新已启用的熔断器仍保留既有状态和样本，停用后重新启用才创建全新的熔断器。重试、deadline、物理连接和热路本身不变。

### Live client outbound request compression

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientRequestCompressionControl` 只控制 Client 本地出站的 Request / StreamData。使用 `UpdateRequestCompressionPolicy(policy)` 时先校验参数，再返回 `UnsupportedByImplementation` 或调用该能力；已封口的内建 Client 返回 `LifecycleClosed`。

仅未来的出站压缩决定读取新快照；provider 协商、入站解压、已捕获的帧决策，以及另行发布与协调的 `SetResponseCompressionPreferenceAsync` 都不变。

### Remote response-compression preference

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkClientResponseCompressionPreferenceControl` 管理 Client 发给对端的响应压缩偏好，与 Client 本地 Request 和 Server 本地 Response 压缩策略独立。使用 `SetResponseCompressionPreferenceAsync`；未实现能力返回 `UnsupportedByImplementation`，内建真正封口时返回 `LifecycleClosed`。

调用先原子发布偏好，然后只等待该次捕获的合格 Ready 会话。取消只退出这个调用方的等待，不撤销偏好、不取消会话控制工作；即使 token 调用前已取消，空 cohort 也可同步完成。相同偏好不增加 generation，但仍按既有流程协调当前 cohort。发布后才 Ready 的连接沿用原 bootstrap/Ready 对账逻辑；其他压缩和热路所有权不变。

### Live server outbound compression

可选的 `SharpLink.Abstractions.Capabilities.ISharpLinkServerResponseCompressionControl` 控制 Server 本地向外发送的 Response / StreamData。继续用 `UpdateResponseCompressionPolicy(policy)` 扩展写入：先检查策略的公共值域，参数无效还是参数异常；合法策略遇到未实现能力或已封口分别返回 `UnsupportedByImplementation` 或 `LifecycleClosed`，不改变旧策略。

仅未来的出站压缩决定读取新快照。不会改变 provider 协商、已捕获的帧决策、入站解压、客户端 Request 压缩或客户端发出的对端 Response 压缩偏好。

## Desired-session publication and rolling refresh

在 `ISharpLinkServer` 上调用 `SharpLink.Server` 提供的 `TryPublishDesiredSessionAsync(...)` 扩展方法，检查返回的 `SharpLinkServerDesiredSessionPublicationResult`。

- 成功时 `Succeeded=true`，并携带当前 immutable `SharpLinkServerDesiredSessionSnapshot`；
- Server 已 Draining/Stopped/Faulted 或 stop seal 已建立时返回 `LifecycleClosed`；
- 未实现可选 `SharpLink.Abstractions.Capabilities.ISharpLinkServerDesiredSessionControl` 时返回 `UnsupportedByImplementation`；第三方实现可以通过该契约提供 typed 发布和 desired 快照，无需 concrete Server。
- 非法 `MaxFramePayloadBytes`、非法 rollout mode、caller cancellation、generation overflow/invariant failure 继续抛异常。

只读取当前配置时，先检查服务端是否实现 `ISharpLinkServerDesiredSessionControl`，再读取该接口的 `DesiredSession`。扩展方法先校验公共参数，再检查取消令牌。令牌已取消时返回已取消的 `ValueTask`，不会查找发布能力或写入配置。服务端实例自己的帧长上限在分派后校验。发布被拒绝时，结果中的 `Snapshot` 为空，原配置保持不变。

Desired configuration generation 与 rolling-refresh intent 是两个不同的 control-plane state。`FutureOnly` 可以推进 desired generation，但不会创建 rolling intent；因此 accept 时固定在旧 generation、之后才完成 handshake 的 session 不会因为 FutureOnly publication 被 catch-up refresh。`RollingRefresh` 才会把当前 desired generation 标记为 rolling target。

同配置的 `RollingRefresh` 不是 no-op：它可以 join 正在进行的 server-owned scan，或在之前 scan 已结束后重新扫描 stale sessions。这允许 `FutureOnly -> same-config RollingRefresh`，也允许 caller 在之前等待被取消后用同一 generation 重试。Rollout 一旦启动由 Server ownership 持有；caller cancellation 只取消该 caller 的 wait，不取消底层 rollout。Server shutdown 才是该工作者的终止边界。

这种语义避免把“desired configuration 已提交”与“某个 caller 是否成功等到通知 cohort 完成”混为一个事务：配置 publication 保持原子，rolling notification 是可重复、幂等趋近的后续 control-plane operation。

## Generation control extension

内建[版本协调](coordinated-version-change.md)使用专用结果类型。两端的 `GetLocalVersionInventory()` 读取本地清单，`QueryPeerVersionInventoryAsync` 查询对端。清单不授予调用权限。内建版本查询和协调扩展在不支持的第三方实现上抛出 `NotSupportedException`。

| 操作 | 结果表示什么 |
| --- | --- |
| 客户端 `DeclareVersionTargetAsync` | `SharpLinkVersionDeclarationResult` 只报告对端观察到的兼容性和策略状态，不发布或绑定注册。 |
| 服务端 `ReplaceAssemblyCoordinatedAsync` | `Replacement` 报告本地发布与旧注册排空，`Peers` 按参与者顺序报告各端结果。`ActivationSent` 只表示发出激活指令。 |
| 客户端 `JoinVersionChangeAsync` | 检查 `Resumed` 确认已准备目标路由。拒绝原因见 `DeclineReason`。断线或取消后先查询清单，再决定是否重试。 |

服务端发布后取消等待不会撤回发布。`ObserveVersionChanges` 的通知可能丢失，恢复时应重新读取清单。

应用也可自行定义[部署清单 RPC](generation-control.md)。例如用 `GetInventoryAsync` 查询清单，用客户端发起的 `SynchronizeAsync` 双工流交换完整快照。上述示例名称和本地部署操作的结果类型由应用定义。早期草案中的 `SharpLink.GenerationControl` 未作为 4.0 包提供。该方案无需反向调用。另行协商 [Peer RPC](rfc/4.0/RFC-002-peer-rpc.md) 也不会授予对端操作本地部署的权限。

每个 endpoint 的本地 inventory 是自己的 source of truth。每个 inventory 携带 `EndpointEpoch`；`Revision` 只在相同 epoch 内可比较。revision 可能重置或声明 authority 切换时必须更换 epoch；观察到新 epoch 时必须接受新的完整 snapshot，即使 revision 数值比旧 epoch 更低。duplex stream 的首个元素应是当前完整 snapshot，后续元素携带该 epoch 内更新后的完整 revision；掉线或重连时重新建流并再次发送当前完整 snapshot，本地 reconciler 只根据收到的 peer 声明决定是否更新自己。

## Audit scope and follow-up boundaries

本契约只统一 expected runtime outcome 的建模规则，不把相邻问题合并成一个大改动。以下行为保持独立演进：

- coordinator running 时新增 cluster 的 readiness / publication 语义；
- health-check API 的 structured result。

Runtime configuration update 与 desired-session publication 的 structured result 已按本页契约纳入统一 control-plane 模型。后续能力可以复用同一条 review rule：expected runtime state 使用 typed result/status，调用方错误和非预期故障继续使用异常。这样可以避免为了“消除异常”而扩大热路径、改变 RPC wire contract，或把互不相关的 control-plane 行为耦合在一次变更中。
