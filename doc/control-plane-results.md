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

当 cluster 是否仍存在本身就是运行时状态的一部分时，built-in coordinator 可使用 `TryGetClusterStatus`：

- 合法且当前存在的 key 返回 `true`，并给出一个 `SharpLinkClusterStatusSnapshot`；
- 合法但当前不存在的 key（包括查询前刚被并发移除）返回 `false`；
- default 或非法 key 是 programmer error，仍抛 `ArgumentException`。

3.0 要求自定义 `ISharpLinkMultiClusterClient` 显式实现上述查询。不要从其他 getter 的异常类型或消息猜测 cluster 是否缺失。

`SharpLinkClusterStatusSnapshot` 记录 child 的 `RuntimeState`（连接状况）和 `Readiness`（是否可接收调用）。显式 `ConnectAsync()` 可以让前者为 `Ready`，而尚未本地启动的 child 仍为 `NotReady`。这是分别观测的不可变值，不是跨域事务快照，也不保证后续操作成功。

2.0.3 的 `GetClusterState` 改用 `GetClusterRuntimeState` 观察连接状况，或用 `GetClusterReadiness` 判断可调用性；不要用前者代替后者。两个 getter 在 cluster 缺失时仍可以抛异常。需要处理并发移除时，用 `TryGetClusterStatus`。

## Runtime configuration updates

Client 和 Server 的 live runtime configuration 使用对应的 `Try...` structured path；当前仍保留的 throwing 兼容入口见各节。built-in runtime 在预期 control-plane 拒绝时返回 `SharpLinkRuntimeConfigurationUpdateResult`；调用方应根据 `Succeeded` 与 `FailureCode` 分支，而不是捕获并解析 `InvalidOperationException`。

稳定 failure code 包括：

- `LifecycleClosed`：draining、Stop/Dispose 已封口或 terminal lifecycle 不再允许 publication；
- `ModeConflict`：互斥 runtime mode 阻止更新，例如 custom endpoint admission 与 built-in circuit breaker；
- `PublicationConflict`：候选生成期间 publication 已发生并发变化；
- `UnsupportedByImplementation`：custom `ISharpLinkClient` / `ISharpLinkServer` 未提供 built-in structured runtime update capability；
- `CandidateRejected`：合法候选被 runtime policy 拒绝且没有 publication。

参数/配置错误、application callback/provider 抛出的异常、caller cancellation、generation exhaustion、内部 invariant 与 fatal runtime failure 仍保持 exception 语义。`Try...` 不负责把这些异常降格成普通 failure result。

Runtime update 的 publication 不变量与 throwing API 相同：候选必须先完整 build/validate，再以一个 generation/immutable snapshot 原子发布；任何 structured rejection 都不得产生 partial publication 或推进 generation。已经开始的 logical call、attempt、message 或 session 继续使用各自 capture boundary 上取得的 generation；成功更新只影响既有契约定义的未来 capture。Stop/Dispose seal 之后不允许新 publication，且 structured path 不引入新的 supervisor、timer、state owner，也不增加 ordinary RPC hot path 的固定分配。

Custom implementation 不会因为调用 structured path 而抛 `NotSupportedException` 作为正常分支。扩展方法会返回 `UnsupportedByImplementation`；如果 custom implementation 需要自己的 live-update capability，应提供对应的显式 contract，而不是依赖 built-in runtime 类型转换或异常消息。

### Live replacement of the original interceptor chain

`SharpLink.Abstractions.ISharpLinkClientInterceptorReplacementControl` 与 `ISharpLinkServerInterceptorReplacementControl` 分别提供两端原有 interceptor 链的快照替换。扩展方法先校验空引用，再检查对应能力；不支持时不枚举调用方提供的序列。内建实现保留原有锁外枚举、完整校验和单次不可变快照发布；枚举故障或空元素仍是异常，不写入局部结果。已经捕获旧快照的 RPC 保留旧链；替换不会主动处置旧拦截器。这两个能力不涉及 `TypedInterceptors` 注册表。

2.0.3 的 `ReplaceInterceptors` 迁移为 `TryReplaceInterceptors`。Client 在首次显式 Connect 失败且仍处于 `Created` 时拒绝；本地生命周期已 `Running` 时，物理重连的瞬态 Faulted 不会单独拒绝。实际 Stop/Dispose 和 Server 生命周期封口后拒绝，不替换原快照。

### Discovery of the existing typed interceptor registry

Client/Server 用 `TryGetTypedInterceptors(out registry)` 发现同一个已有 typed registry；未提供 `ISharpLinkTypedInterceptorRegistryProvider` 返回 `false` 和 `null`，不试探调用根接口的 throwing 属性。内建两端保留原 `TypedInterceptors` 便利属性；外部 decorator 可显式转发底层已有的、真正被运行时使用的 registry。该能力不提供从零构造 registry 或执行内部链的 SPI，也不改变现有注册、代次捕获、动态更新或 RPC 数据路径。这与旧链整份 replacement capability 独立。

### Live session flush policy

Client 和 Server 使用同一个可选能力 `SharpLink.Runtime.ISharpLinkRpcSessionFlushControl`。它与生命周期接口分离：第三方实现只在确实能原子更新自己管理的 session 时才实现它。仅用 Client / Server 包的应用可以通过它们依赖的 Runtime 包访问此接口及快照类型；不必引用 concrete runtime 类型。如果只持有 `ISharpLinkClient` 或 `ISharpLinkServer`，继续用对应的 `TryUpdateRpcSessionFlushPolicy` 扩展方法；未实现能力时返回 `UnsupportedByImplementation`。读取快照前可用 `is ISharpLinkRpcSessionFlushControl` 检查能力，原读取扩展仍对不支持的实现抛 `NotSupportedException`。

从 2.0.3 迁移时，将 throwing 的 `UpdateRpcSessionFlushPolicy(size, latency)` 换成 `TryUpdateRpcSessionFlushPolicy(size, latency)`，并按 `FailureCode` 处理拒绝；旧写入口本阶段仍保留，仅转发到同一份 publication 实现。size/latency 不为正时仍抛参数异常；同一组配置不推进 generation，封口后的拒绝也不改变快照。Client 正在重连时，短暂的连接 `State.Faulted` 并不是 lifecycle 封口；若 lifecycle 仍为 Running，可以继续发布配置。旧 throwing 写入口现在也遵循同一个边界，不再因连接的瞬态 Faulted 单独拒绝。

### Live telemetry detail policy

可选的 `SharpLink.Abstractions.ISharpLinkTelemetryDetailControl` 让 Client、Server 和第三方实现共用控制契约。继续通过 Client/Server 的 `TryUpdateTelemetryDetailPolicy(mode)` 扩展写入；未实现该能力时返回 `UnsupportedByImplementation`，无效 mode 在检查能力前抛出参数异常。2.0.3 的 `UpdateTelemetryDetailPolicy` 还可用，但只转发到同一发布逻辑并将预期拒绝转回异常。Client 只在实际 lifecycle 封口时拒绝，不再因重连时的瞬态连接 Faulted 拒绝旧写入口。

Server 也使用生命周期边界：Stop 封口前成功提交完整代次，封口后返回 `LifecycleClosed` 而不改快照。相同模式不推进代次。已开始调用的 telemetry 捕获点、事件字段与基本模式的行为不变，普通 RPC 照常读已发布快照，不拿控制面锁。

### Live active-RPC capacity

可选的 `SharpLink.Abstractions.ISharpLinkServerCallCapacityControl` 只管理同时活跃的 RPC：每连接和全服务端两项上限作为一个不可变值原子更新。它不要求实现握手/连接 admission 或业务 admission policy。使用既有 `TryUpdateCallCapacity(perConnection, perServer)` 扩展时，先校验参数范围，未实现能力的合法请求返回 `UnsupportedByImplementation`。2.0.3 旧 `UpdateCallCapacity` 暂留为转发，同一份实现不会因降低上限取消已经获准的调用；Stop 封口后的拒绝不改变任一上限。

### Live connection and handshake admission

`SharpLink.Abstractions.ISharpLinkServerConnectionAdmissionControl` 是独立可选能力，不要求实现 active-RPC 容量或业务 admission。已有的 `TryUpdateConnectionAdmission(configure)` 先检查参数和能力；不支持时不运行 configure，支持时在生命周期锁外只运行一次，并把校验后的完整目标对交给能力。回调异常照常传播。Configure 未指定握手上限时按原有默认值向连接上限收敛；直接传 0 时沿用只受连接上限约束的语义。

旧 `UpdateConnectionAdmission` 是同一发布的 throwing 转发。正常 Stop 的封口继续拒绝后续发布；内建实现也使 terminal Faulted 和发布串行，避免终止后还推进旧候选。更新目标不关闭或取消已有连接/握手，accept 与 handshake 仍使用原有原子读取和 lease 归还点。

### Live business admission

可选的 `SharpLink.Server.ISharpLinkServerAdmissionControl` 负责整份业务 admission policy 的启用、替换和停用，独立于连接、握手和 active-RPC 硬容量。原有 `TryEnableAdmissionControl`、`TryUpdateAdmissionControl` 和 `TryDisableAdmissionControl` 扩展通过该能力分派，不再要求 concrete Server。空 configure 是参数错误；未支持能力时返回 `UnsupportedByImplementation`，不会执行 configure。内建 Update 先确认已启用且未封口；Enable 与 Update 都在 registry 锁外执行 configure，配置校验和 configure 自身的异常仍会传播。

更新只在捕获的启用代次仍然是当前代次时发布。更新遇到停用返回 `ModeConflict`，被另一启用代次取代返回 `PublicationConflict`；重复停用成功，重复启用冲突。正常 Stop 已封口时不允许写入：若 configure 执行期间 kernel 已封口，返回 `LifecycleClosed` 而不创建候选；若关闭发生在绑定或注册中，只处理 kernel 自身的关闭并回收未发布绑定；若候选已建，则在现有发布门拒绝并回收候选。2.0.3 的旧 throwing 写入口暂留，转发到同一 writer：已封口的旧 Update 现在也在准备候选之前拒绝。已开始的 RPC 仍持原 generation，未来捕获才观察到变更；速率、并发额度与分区 lineage 继续遵循原有所有权和发布顺序。

### Live client request-timeout fallback

可选的 `SharpLink.Abstractions.ISharpLinkClientRequestTimeoutControl` 同时提供快照、`TryUpdateRequestTimeout` 和 `TryDisableRequestTimeout`。扩展方法先做公共参数检查，再返回 `UnsupportedByImplementation` 或调用相应能力。只保留结构化写入口；旧 `UpdateRequestTimeout` / `DisableRequestTimeout` 迁移到相应 Try 方法。读取和 Builder 配置保持。连接瞬态 Faulted 不封口；Stop 封口后拒绝，不改变当前 generation。

这里改的是未来 logical RPC 的客户端默认超时，方法超时或继承期限依然可以优先，已捕获的调用、拦截器恢复、重试和流不会被重新计算。显式设置与自动推荐来源仍有区别；重复同一完整策略是无变更。

### Live client logical RPC retries

可选的 `SharpLink.Abstractions.ISharpLinkClientRetryControl` 提供只读快照、三个 `TryUpdateRetryPolicy` 重载和 `TryDisableRetry`。扩展方法先检查空引用；未提供能力时返回 `UnsupportedByImplementation`，不读取应用自有 options 的属性。支持时，limits 的四个属性各读取一次，校验后以不可变快照分派；不会在能力调用时再读取调用方原 options。无效配置或属性 getter 抛出的异常照常传播。自定义策略对象仍保留其引用，不在发布时调用它。

2.0.3 的三个 `UpdateRetryPolicy` 重载和 `DisableRetry` 改用同形 Try 入口。真正生命周期封口后返回 `LifecycleClosed`，瞬态连接 Faulted 不是单独的封口。设置相同完整配置或重复停用不推进代次；禁用是已支持能力的一种状态，不是“不支持”。只有后续符合条件的幂等 Unary 才捕获新代次，已开始的逻辑 RPC（即使挂起在拦截器或 retry delay 中）仍使用原策略与限额。既有默认重试边界、等待和取消语义不变。

### Live client heartbeat

可选的 `SharpLink.Abstractions.ISharpLinkClientHeartbeatControl` 提供完整快照、`TryUpdateHeartbeat` 两值更新和 `TryUpdateHeartbeatInterval` / `TryUpdateHeartbeatTimeout` 单值更新。扩展方法在检查能力前校验 client 非空、正值与完整 pair 的 `timeout > interval`；仅传一个值时，不在扩展上读取快照，内建实现等到同一发布锁内读取另一值并完成交叉校验，避免两个并发单值更新互相覆盖。若已封口，正值单值更新先返回 `LifecycleClosed`；未提供能力的合法请求返回 `UnsupportedByImplementation`。

2.0.3 的三个 heartbeat 写入口改用同形 Try 入口；瞬态连接 Faulted 不会在 Client 生命周期仍开放时单独拒绝。相同完整配置不推进 generation 也不唤醒。真正变更在锁外唤醒旧等待，沿用最后 Ping 的调度锚和既有 peer-activity age，不从更新时间重新计时，Stop 也不创建新等待。

### Live client connection-pool sizing

`SharpLink.Client.ISharpLinkClientConnectionPoolSizingControl` 是拥有连接池的 Client 可选能力；快照标明固定池或端点集群。两种更新均在检查能力前校验数值形状。未支持返回 `UnsupportedByImplementation`，选错当前池类型返回 `ModeConflict`，已封口返回 `LifecycleClosed`。内建集群的上限低于既有 Ready 目标仍是非法配置异常；同值不推进代次。2.0.3 的 throwing 扩展暂留，转发到唯一发布器；尚未封口的短暂物理 Faulted 不再让旧入口独立拒绝。

发布和版本仍用原来的锁与完整限额更新。固定池下增加最小值仍由既有重连机制补齐，不发起新的后台所有者；缩容使用原有收敛流程，剩余活动调用不会被临时截断。这项能力不改变 endpoint selector 或 Request 选择。

### Live client endpoint selection

`SharpLink.Client.ISharpLinkClientEndpointSelectionControl` 提供 `TryGetEndpointSelectionPolicySnapshot`、`TryUpdateLoadBalancing` 与 `TryUpdateEndpointSelector`。没有相应能力或当前为固定端点时，读取方式返回 `false`；旧 Get 转发且继续抛 `NotSupportedException`。合法写请求在缺能力、当前拓扑不适用、生命周期已封口时分别得到 `UnsupportedByImplementation`、`ModeConflict`、`LifecycleClosed`，非法枚举或空 selector 抛参数异常。

2.0.3 的 throwing 写扩展暂留为唯一 writer 的转发：拓扑不适用/没有能力映射为不支持，已封口映射为 `InvalidOperationException`；同时发生时 canonical 先判断封口。只影响后续新物理 attempt 所捕获的选择策略；不会执行用户 selector 来验证发布，也不会重建拓扑或重拨健康连接。现有选择算法、代次/游标、重试边界和连接池不变。

### Live client reconnect timing

可选的 `SharpLink.Abstractions.ISharpLinkClientReconnectControl` 提供只读策略与 `TryUpdateReconnectPolicy(policy)`。扩展方法先检查 client/policy 非空，再分派到能力；未支持返回 `UnsupportedByImplementation`。策略是构造时已验证的不可变值；同值成功但不替换、不唤醒等待。内建 Client 封口后返回 `LifecycleClosed`，仍能读取最后一次策略。2.0.3 的旧 `UpdateReconnectPolicy` 迁移为 `TryUpdateReconnectPolicy`，保 `GetReconnectPolicy` 读端；若 Client 仍 Running，重连期间暂态连接 Faulted 不影响发布。

成功更新仅唤醒已挂起的重连延时，不取消正在拨号的连接，也不发起首次 Connect。正在拨号的重连在返回后按最新完整策略结算，原退避位置、失败连续次数和 Ready 计时历史保留。逻辑 RPC 重试和 heartbeat 调度不变。

### Live client endpoint admission and circuit breaker

可选的 `SharpLink.Abstractions.ISharpLinkClientEndpointAdmissionControl` 和 `ISharpLinkClientCircuitBreakerControl` 分别提供快照、`TryUpdate...` 和 `TryDisable...`。实现自定义准入并不要求实现熔断器（反之亦然）；扩展方法先校验空引用，缺失能力返回 `UnsupportedByImplementation`。为配置熔断器，支持时只读取应用 options 的五个属性各一次，校验后把不可变值传给能力；无效值和用户 getter 异常照常传播。缺失能力时不会调用 options getter。

内建 Client 的两组操作使用同一个发布锁和 generation：两种模式互斥，必须用匹配的入口停用当前模式再启用另一种，否则返回 `ModeConflict`；同一对象的自定义策略、等值熔断配置或停用已停用模式不推进代次。Stop 封口后返回 `LifecycleClosed`，保持最后快照；连接上的瞬态 Faulted 本身不封锁仍开放的本地生命周期。2.0.3 的四个 endpoint admission / circuit breaker 写入口改用对应 Try 方法，读取仍保留。

自定义策略不在发布时执行。已开始的 attempt 继续与自己捕获的 admission owner 结算；更新已启用的熔断器仍保留既有状态和样本，停用后重新启用才创建全新的熔断器。重试、deadline、物理连接和热路本身不变。

### Live client outbound request compression

可选的 `SharpLink.Abstractions.ISharpLinkClientRequestCompressionControl` 只控制 Client 本地出站的 Request / StreamData。使用 `TryUpdateRequestCompressionPolicy(policy)` 时先校验参数，再返回 `UnsupportedByImplementation` 或调用该能力；已封口的内建 Client 返回 `LifecycleClosed`。2.0.3 的旧 throwing 写入口暂留并转发到同一份发布逻辑。重连期间的瞬态连接 Faulted 不是 Client 生命周期封口，只要 lifecycle 允许，旧写入口现在也可以更新本地策略。

仅未来的出站压缩决定读取新快照；provider 协商、入站解压、已捕获的帧决策，以及另行发布与协调的 `SetResponseCompressionPreferenceAsync` 都不变。

### Remote response-compression preference

可选的 `SharpLink.Abstractions.ISharpLinkClientResponseCompressionPreferenceControl` 管理 Client 发给对端的响应压缩偏好，与 Client 本地 Request 和 Server 本地 Response 压缩策略独立。使用 `TrySetResponseCompressionPreferenceAsync`；未实现能力返回 `UnsupportedByImplementation`，内建真正封口时返回 `LifecycleClosed`。2.0.3 的 throwing 写入口暂留并转发同一发布核心；Client 仍可工作时，瞬态连接 Faulted 不再让旧入口单独拒绝。

调用先原子发布偏好，然后只等待该次捕获的合格 Ready 会话。取消只退出这个调用方的等待，不撤销偏好、不取消会话控制工作；即使 token 调用前已取消，空 cohort 也可同步完成。相同偏好不增加 generation，但仍按既有流程协调当前 cohort。发布后才 Ready 的连接沿用原 bootstrap/Ready 对账逻辑；其他压缩和热路所有权不变。

### Live server outbound compression

可选的 `SharpLink.Abstractions.ISharpLinkServerResponseCompressionControl` 控制 Server 本地向外发送的 Response / StreamData。继续用 `TryUpdateResponseCompressionPolicy(policy)` 扩展写入：先检查策略的公共值域，参数无效还是参数异常；合法策略遇到未实现能力或已封口分别返回 `UnsupportedByImplementation` 或 `LifecycleClosed`，不改变旧策略。内建 2.0.3 throwing 写入口只转发到同一份发布逻辑，旧接口声明暂留。

仅未来的出站压缩决定读取新快照。不会改变 provider 协商、已捕获的帧决策、入站解压、客户端 Request 压缩或客户端发出的对端 Response 压缩偏好。

## Desired-session publication and rolling refresh

Desired-session publication 同样遵循上述边界。`ISharpLinkServer.PublishDesiredSessionAsync(...)` 保留为 throwing convenience API；对 orchestration 来说，canonical path 是 `TryPublishDesiredSessionAsync(...)`，返回 `SharpLinkServerDesiredSessionPublicationResult`：

- 成功时 `Succeeded=true`，并携带当前 immutable `SharpLinkServerDesiredSessionSnapshot`；
- Server 已 Draining/Stopped/Faulted 或 stop seal 已建立时返回 `LifecycleClosed`；
- 未实现可选 `SharpLink.Abstractions.ISharpLinkServerDesiredSessionControl` 时返回 `UnsupportedByImplementation`；第三方实现可以通过该契约提供 typed 发布和 desired 快照，无需 concrete Server。
- 非法 `MaxFramePayloadBytes`、非法 rollout mode、caller cancellation、generation overflow/invariant failure 继续抛异常。

调用开始时 token 已取消则不写配置。旧 throwing 写入口继续沿用同一发布核心；可选契约只替换 structured 扩展的分派，不改变 session 固定配置、worker 生命周期或等待语义。

Desired configuration generation 与 rolling-refresh intent 是两个不同的 control-plane state。`FutureOnly` 可以推进 desired generation，但不会创建 rolling intent；因此 accept 时固定在旧 generation、之后才完成 handshake 的 session 不会因为 FutureOnly publication 被 catch-up refresh。`RollingRefresh` 才会把当前 desired generation 标记为 rolling target。

同配置的 `RollingRefresh` 不是 no-op：它可以 join 正在进行的 server-owned scan，或在之前 scan 已结束后重新扫描 stale sessions。这允许 `FutureOnly -> same-config RollingRefresh`，也允许 caller 在之前等待被取消后用同一 generation 重试。Rollout 一旦启动由 Server ownership 持有；caller cancellation 只取消该 caller 的 wait，不取消底层 rollout。Server shutdown 才是该工作者的终止边界。

这种语义避免把“desired configuration 已提交”与“某个 caller 是否成功等到通知 cohort 完成”混为一个事务：配置 publication 保持原子，rolling notification 是可重复、幂等趋近的后续 control-plane operation。

## Generation control extension

应用自有的[部署清单 RPC](generation-control.md) 不返回“执行命令”的 structured result，因为 peer 不能 stage/activate 对端。SharpLink 当前只允许 Client 发起 RPC，因此声明面使用 `GetInventoryAsync` 供 Client 查询 Server，并使用 Client 发起的 `SynchronizeAsync` duplex stream 双向交换完整 generation inventory/revision；Server 不需要、也不能反向发起 Request。

本地 `ISharpLinkGenerationProvider` 的 stage/validate/activate/drain 继续使用 `SharpLinkGenerationOperationStatus`：`Succeeded`、`AlreadySatisfied`、`ProcessReplacementRequired`、`Rejected` 或 `Unsupported`；`Message` 只用于诊断。非法 descriptor、caller cancellation、application-owned artifact/provider fault 与内部 invariant failure 仍通过异常传播。

每个 endpoint 的本地 inventory 是自己的 source of truth。每个 inventory 携带 `EndpointEpoch`；`Revision` 只在相同 epoch 内可比较。revision 可能重置或声明 authority 切换时必须更换 epoch；观察到新 epoch 时必须接受新的完整 snapshot，即使 revision 数值比旧 epoch 更低。duplex stream 的首个元素应是当前完整 snapshot，后续元素携带该 epoch 内更新后的完整 revision；掉线或重连时重新建流并再次发送当前完整 snapshot，本地 reconciler 只根据收到的 peer 声明决定是否更新自己。

## Audit scope and follow-up boundaries

本契约只统一 expected runtime outcome 的建模规则，不把相邻问题合并成一个大改动。以下行为保持独立演进：

- coordinator running 时新增 cluster 的 readiness / publication 语义；
- health-check API 的 structured result。

Runtime configuration update 与 desired-session publication 的 structured result 已按本页契约纳入统一 control-plane 模型。后续能力可以复用同一条 review rule：expected runtime state 使用 typed result/status，调用方错误和非预期故障继续使用异常。这样可以避免为了“消除异常”而扩大热路径、改变 RPC wire contract，或把互不相关的 control-plane 行为耦合在一次变更中。
