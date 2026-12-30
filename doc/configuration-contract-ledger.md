# 4.0 配置合同台账

## 4.0 配置入口

以下各族说明配置由谁保存、何时采用。完整的调用顺序见[生效矩阵](configuration-lifetimes.md)，取值范围见[限制与调优](limits-and-tuning.md)。升级时先核对这些变化。

| 入口 | 配置归属和结果 |
| --- | --- |
| `SharpLinkClientBuilder` | 4.0 客户端构建入口。调用前不再一律要求显式准备。连接前的声明、代理策略和调用中的等待分别见 F02、F09 与[公开调用语义](public-rpc-semantics.md)。 |
| 运行时策略 | 超时、重试、心跳、重连、端点选择、连接池、准入、压缩、flush 和遥测详情按各自能力发布。`Update*`、`Enable*`、`Disable*` 及异步响应压缩偏好返回的结果应检查 `Succeeded`、`FailureCode`。整链替换保留 `TryReplaceInterceptors`。会话目标、多集群变更及版本协调有各自的[结果合同](control-plane-results.md)。 |
| Peer RPC | 监听端和拨号端独立声明服务与认证。启用和服务发布见 F08，入站准入与拦截见 F06、F09。 |
| 灰度与自省 | 同一物理连接可保留主代和候选代。准备、路由、退场见 F04。自省得到纯数据契约描述，调用仍需实际授权。见 [RFC-003](rfc/4.0/RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)。 |
| JSON-RPC | 网关独立使用 [JsonRpcBridgeOptions](../src/SharpLink.Interop.JsonRpc/JsonRpcBridgeOptions.cs) 设置身份验证、授权、发现许可、消息、批量和流窗口限制。见[网关配置](json-rpc.md)。 |

## 核对边界

下表保留 3.0 历史清册，配置语义基线为 [dev `16496c07`](https://github.com/SunSi12138/SharpLink/commit/16496c07ac4f024e0262ef08176f072fbedcc8ba)，当时的迁移对照为 [v2.0.3](https://github.com/SunSi12138/SharpLink/releases/tag/v2.0.3)。这份台账用来查配置的所有者、生效点和去留，不替代 [生效矩阵](configuration-lifetimes.md)、[限制与调优](limits-and-tuning.md)、[Result 合同](control-plane-results.md) 或正式发布签核。

- 名称和重载以该提交的 [3.0 API 快照](https://github.com/SunSi12138/SharpLink/tree/16496c07ac4f024e0262ef08176f072fbedcc8ba/eng/public-api/3.0.0) 为索引。配置入口含 Client/Server/MultiCluster/RuntimeContext Builder、Hosting 和所列 transport 扩展/endpoint factory；不把构造函数、`Build`/`Create` 和只读状态查询计作配置入口。直接 transport 构造和生成式配置入口另按 F03/F05/F07/F08/F09 的链接追踪，不藏在这些计数里。
- 每个签名、字段及能力只在表中登记一族；`×N` 表示同名重载数量。“全部”指此 API 基线上该类型的全部**公开实例属性**，不含静态默认或纯方法；共享的 `SharpLinkFlowControlOptions` 按实际所有者拆字段。在线列计前缀 `ISharpLink`、后缀 `Control` 的命名能力，不把每个便利扩展重复当成新引擎。新增或改名成员时同步归属与证据；“全部”不是自动签核新字段。运行时配置的结构化结果及预期错误见 [#1200 的 Result 合同](control-plane-results.md#review-rule)。
- **保留**表示该入口/选项存在实际所有者和读者，**澄清**只修合同说明；已经迁移的入口引用既有指南，不恢复也不新增。一组中的延期不等于功能不可用；缺证据或由别的专项裁决的项目单列。没有限定的外部协作者内部行为不属于框架承诺。

| 族 | Builder／Hosting／Transport 配置签名 | Options/Policy 实例属性 | `ISharpLink*Control` |
| --- | ---: | ---: | ---: |
| F01 Runtime、Profile 与本地池 | 12 | 9 | 0 |
| F02 Protocol、wire credit 与 DesiredSession | 2 | 9 | 1 |
| F03 Transport、socket 参数、本地队列与 flush | 25 | 15 | 1 |
| F04 Client 拓扑、DNS、连接池与多集群 | 11 | 16 | 3 |
| F05 Deadline、Retry、心跳、重连、Endpoint admission／Breaker | 18 | 15 | 6 |
| F06 Server 活跃 RPC、连接/握手与业务 admission | 2 | 26 | 3 |
| F07 生成期 Codec、协商压缩与发送策略 | 2 | 5 | 3 |
| F08 Hosting、服务生命周期、认证与错误策略 | 17 | 0 | 0 |
| F09 拦截器、调用上下文与 Proxy 选项 | 12 | 2 | 2 |
| F10 日志、Telemetry detail、支持快照 | 3 | 4 | 1 |
| 合计 | 104 | 101 | 20 |

以上三个计数仅对应当时的固定快照。下方 F01–F10 沿用分类编号并列入 4.0 入口，历史链接按原提交保留，当前签名以本版本源码为准。 [功能组合清单](../eng/perf/feature-profiles.json) 引用这些固定 ID；未实现的组合不算验证通过。

## f01: Runtime、Profile 与本地池

**生效阶段：**Client/Server 的 Build，或独立 RuntimeContext 的 Compile/Build；这些选项没有通用在线 setter。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseBufferWriterPool`、`UseRuntime`、`UseStateStoreConcurrency`、`UseTimeProvider`；Server Builder：`UseBufferWriterPool`、`UseRuntime`、`UseStateStoreConcurrency`、`UseTimeProvider`；RuntimeContext Builder：`Configure`、`ConfigureBufferPool`、`ConfigureStateStores`、`UseTimeProvider` |
| Options/Policy 实例属性 | `SharpLinkRuntimeOptions`（5 项，含 `MaxPooledDtoSnapshotBytes`）；`BufferWriterPoolOptions`（全部 3 项）；`RuntimeConcurrencyOptions`（全部 2 项） |
| 在线能力接口 | — |

- 保留 `UseRuntime`、pool/state-store 便利入口及独立 builder；它们写入各自草稿，Compile 克隆并校验，Build 实例化。`RuntimeContext.Options` 是副本，不是在线控制。嵌套的 Protocol、FlowControl、Compression 是同一根配置的入口，具体叶字段见 F02、F03、F06、F07。
- `MaxPooledDtoSnapshotBytes` 限制同一运行时上下文的生成式 DTO 快照池保留量，默认估算 1 MiB，0 停用保留。详见[缓存预算](limits-and-tuning.md#buffer-与-state-store)。
- 保留默认 `Balanced`。Profile 只填尚未显式配置的项目，显式值即使等于默认也优先；不要把 Profile 当成热切换。Writer 池与 state store 的字节、计数与聚合上限采用 [调优表](limits-and-tuning.md#buffer-与-state-store)。应用提供的 `TimeProvider` 保留引用，不深克隆其内部状态。
- 证据：[构建冻结快照](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Runtime/SharpLinkRuntimeContextTests.cs#L84-L141)；[Builder→实际池和状态表](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Builder/BuilderConfigurationEffectivenessTests.cs#L15-L94)。跨类型的真实驻留、峰值回落及是否暴露新的容量旋钮由 [#1213](https://github.com/SunSi12138/SharpLink/issues/1213) 裁决，此处不改现有边界。

## f02: Protocol、wire credit 与 DesiredSession

**生效阶段：**Build 硬上限 → 物理 Accept 捕获 → handshake 协商 → Session；运行时只对显式受支持字段发布配置。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseProtocol`、`RegisterContract<T>()`、`RequireContract<T>()`、`DisableImplicitContractBinding()`；Server Builder：`UseProtocol` |
| Options/Policy 实例属性 | `SharpLinkProtocolOptions`（10 项，含握手预算、方法路由配额和可移植配置）；`SharpLinkServerDesiredSessionConfiguration`（全部 1 项）；`SharpLinkFlowControlOptions`：`ConnectionReceiveWindowBytes`、`StreamReceiveWindowBytes` |
| 在线能力接口 | `ISharpLinkServerDesiredSessionControl` |

- 保留 `UseProtocol` 作为 `UseRuntime(x => x.Protocol...)` 的便利入口；两者写同一个 draft，同属性后写优先。协议各字段的默认值、单位与范围见 [Protocol 默认值](limits-and-tuning.md#protocol-默认值)；连接收窗口必须不少于 stream 收窗口。wire credit 消耗／归还不等于重写协商窗口。
- [协议 v3](protocol-v3.md) 默认声明带有线协议指纹的静态契约。显式注册替换隐式清单。必需声明优先，同一契约的可选声明不会降低其要求。关闭隐式声明仍可显式声明和按需绑定。认证通过后，缺少必需契约或签名不兼容会导致连接失败。
- `MaxHandshakeBindEntries` 默认 256。客户端按本机帧上限和 `KnownPeerHandshakeFramePayloadBytes`（默认 1 KiB）的较小值分别估算声明和成功回执，剩余前向声明可在 Ready 前补充绑定。服务端按 `MaxMethodRoutesPerConnection` 独立限制会话内活动方法路由总数。详见[握手绑定预算](limits-and-tuning.md#握手绑定预算)。
- 保留 `TryPublishDesiredSessionAsync`：目前唯一字段 `MaxFramePayloadBytes`，合法目标 `1 KiB..当前 Server 的 Build hard ceiling`。`FutureOnly` 仅影响之后物理 Accept 捕获；`RollingRefresh` 让有能力的端点另建 Session，不改旧 Session 的协议、identity、窗口或 codec。错误及取消边界见 [Session 发布和滚动刷新](session-refresh.md#publication-and-rollout-intent)。
- 证据：[本地正常 TCP FutureOnly 旧／旧／新上限](https://github.com/SunSi12138/SharpLink/issues/1212#issuecomment-7622232984)、[既有 TCP/SHM Rolling 执行](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.NStudyCombinedRollingRefresh.cs#L9-L13)。前者为特定提交的专项收据，不当成正式发布或额外 regression guard。

## f03: Transport、socket 参数、本地队列与 flush

**生效阶段：**传输构造／配置 → Build 或物理 Connect/Accept → 发送泵；结构性参数不因在线 flush 更新而变。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseRpcSessionFlush`、`UseTransport`；Server Builder：`ListenOn`、`UseRpcSessionFlush`、`UseTransport`；Client transport 扩展：`UseNamedPipe`、`UseTcp` ×2、`UseUds`、`UseAnonymousPipe`、`UseSharedMemory`；Server transport 扩展：`UseNamedPipe`、`UseTcp` ×4、`UseUds`、`UseAnonymousPipe`、`UseSharedMemory`；Client endpoint factory：`NamedPipes`、`SharedMemory`、`Sockets` ×2 |
| Options/Policy 实例属性 | `SharpLinkFlowControlOptions`：`MaxPreCreditSerializedBytes`、`MaxSendQueueBytes`；`SocketTransportOptions`（全部 7 项）；`NamedPipeTransportOptions`（全部 1 项）；`SharedMemoryTransportOptions`（全部 3 项） |
| 在线能力接口 | `ISharpLinkRpcSessionFlushControl` |

- 保留两端各 transport overload 和 endpoint factory。构造、配置回调、绑定及物质化阶段按 [公开入口阶段索引](configuration-lifetimes.md#公开入口按执行阶段索引) 与 [传输](transports.md) 分开：不能把 Server 明文 `UseTcp` 的立即 bind/listen 套到 Client 或所有自定义 transport。现有 v2.0.3 Server 字符串地址重载迁移见传输文档；不更改安全例外。
- `SocketTransportOptions` 默认 `NoDelay=true`、`KeepAlive=true`、空闲 `30 s`、间隔 `10 s`、重试 `3`；显式 time/interval 必须为正且不超过 `int.MaxValue` 秒、次数为正。缓冲单位为字节，`null` 不设置 socket buffer，显式值须为正。NamedPipe `AllowCrossUserAccess` 默认 false。SharedMemory ring 与 spin 的 `null` 用 Profile，`0` spin 表示不自旋，范围 `0..4096`；本层 `HandshakeTimeout` 默认 `10 s`，为正且至 `int.MaxValue` 毫秒，不与 TLS 或 Protocol 超时合并。来源：[socket](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/Transport/SocketTransportV2.cs#L4-L54)、[NamedPipe](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/Transport/NamedPipeTransportOptions.cs#L4-L18)、[SharedMemory](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/Transport/SharedMemoryTransportOptions.cs#L6-L68)。
- 两个本地 byte budget 及其边界见 [Flow control 默认值](limits-and-tuning.md#flow-control-默认值)，不与 wire window 互换。如需按 16 KiB 或 1 ms 发送一批，可在客户端或服务端调用 `UseRpcSessionFlush(16 * 1024, TimeSpan.FromMilliseconds(1))`。未配置时 LowLatency 逐帧，Balanced／Throughput threshold 分别 `16/64 KiB`、没有显式定时批窗；显式阈值（字节）和 `TimeSpan` 必须为正。[在线 flush](control-plane-results.md#live-session-flush-policy) 由本端所有者发布并通知既有发送泵，不重建连接或重置全批计时。来源：[显式 FlushOptions](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/RpcSessionFlushOptions.cs#L3-L20)、[Profile flush 默认值](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/RpcSessionFlushPolicyState.cs#L35-L73)。
- 仍待逐平台实包确认的是自定义 factory 和 OS 最终采用的 socket 值，不把框架设置请求解释为各平台必须给出相同有效缓冲或吞吐。

## f04: Client 拓扑、DNS、连接池与多集群

**生效阶段：**静态集合在 Compile 冻结、factory 在 Build materialize；动态解析按新拓扑；线上 pool/selector/slot 各自发布。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseCluster`、`UseConnectionPool`、`UseDnsEndpoints`、`UseEndpointResolver`、`UseEndpointSelector`、`UseEndpoints`、`UseLoadBalancing`；MultiCluster Builder：`AddCluster`、`Configure` |
| Options/Policy 实例属性 | `SharpLinkDnsResolverOptions`（全部 5 项）；`SharpLinkConnectionPoolOptions`（全部 3 项）；`SharpLinkClusterOptions`（全部 5 项）；`SharpLinkMultiClusterOptions`（全部 3 项）；`SharpLinkMultiClusterSlotOptions`（全部 1 项） |
| 在线能力接口 | `ISharpLinkClientConnectionPoolSizingControl`、`ISharpLinkClientEndpointSelectionControl`、`ISharpLinkMultiClusterMutationControl` |

- 保留固定池与静态／动态 cluster 的独立入口。固定池默认和 Throughput 的例外见 [调优表](limits-and-tuning.md#连接与-topology)，显式 `UseConnectionPool` 优先。不要把初始 `MinConnections=1` 当成最大连接数。通过 `UpdateFixedConnectionPoolSizing` 或 `UpdateClusterConnectionPoolSizing` 缩容、已有调用排空和 topology 各有所有者，见 [池 sizing](control-plane-results.md#live-client-connection-pool-sizing)、[选择策略](client-endpoint-selection-policy.md)。
- 服务器 `StageCanaryAsync` 成功后，服务端可用 `SetCanaryRouter` 为未指定代次的兼容新绑定选代。客户端对已准备的普通代理或纯 Schema 视图逐连接使用 `PrepareCanaryAsync`，检查布尔结果。`WatchCanary` 可跟踪目录变化。两代可用时，`SharpLinkWeightedGenerationRouter.CanaryWeightPercent` 在 0–100 间设置，默认 0。`RollbackToPrimary()` 只归零权重。逐连接确认或撤销用 `PromoteCanaryAsync` 或 `DiscardCanaryAsync`。见[路由配置](../src/SharpLink.Client/SharpLinkClient.Canary.cs)。
- 内置 DNS 默认 `30 s`，最小 `1 s`、最大 `5 min`；三值须为正且 min≤max，结果夹到范围，jitter 默认 `0.2`、合法 `0..1`，`AddressFamily=null` 接受 A/AAAA，显式仅支持 IPv4/IPv6。`UseDnsEndpoints` 回调在配置期执行并克隆校验 options；运行的是已配置 resolver 的发现/更新，不把 DNS options 当可在线热改字段。见 [DNS 字段](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkEndpointResolvers.cs#L132-L175)、[实际调度](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkEndpointResolvers.cs#L375-L389)、[Builder](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpClientBuilder.cs#L338-L358)。
- 多集群 `MaxClusters/MaxTotalConfiguredConnections/MaxConcurrentClusterConnects` 默认 `16/64/4`，合法计数 `1..256`、`1..16384`、`1..64`；`AllowDynamicContracts` 默认 false。最后一项限制同时进行的物理拨号，不占已建立连接的名额。`AddCluster` 回调同步，coordinator Build 冻结/实例化，child 显式 timeout 优先；运行中的 Add/Replace/Remove 不重新修改旧 builder，按 [结构化 mutation](control-plane-results.md#multi-cluster-mutations) 和 [多集群](dynamic-modules-and-multicluster.md) 处理。来源：[Options](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkMultiClusterOptions.cs#L4-L47)、[捕获和覆盖用例](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Client/SharpLinkMultiClusterTimeoutPolicyTests.cs#L10-L79)。

## f05: Deadline、Retry、心跳、重连、Endpoint admission／Breaker

**生效阶段：**timeout/retry 属于逻辑调用，endpoint admission 属于物理 attempt；heartbeat/reconnect 按各自等待边界读新值。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`DisableRequestTimeout`、`UseCircuitBreaker`、`UseEndpointAdmission`、`UseHeartbeat`、`UseHeartbeatInterval`、`UseHeartbeatTimeout`、`UseReconnectPolicy`、`UseRequestTimeout` ×2、`UseRetry`、`UseRetryPolicy`；Server Builder：`UseHeartbeat`、`UseHeartbeatCheckInterval`、`UseHeartbeatTimeout`、`UsePeerRetry`；MultiCluster Builder：`DisableRequestTimeout`、`UseRequestTimeout` ×2 |
| Options/Policy 实例属性 | `SharpLinkRetryOptions`（全部 4 项）；`SharpLinkCircuitBreakerOptions`（全部 5 项）；`SharpLinkReconnectPolicy`（全部 6 项） |
| 在线能力接口 | `ISharpLinkClientCircuitBreakerControl`、`ISharpLinkClientEndpointAdmissionControl`、`ISharpLinkClientHeartbeatControl`、`ISharpLinkClientReconnectControl`、`ISharpLinkClientRequestTimeoutControl`、`ISharpLinkClientRetryControl` |

- 保留 Client 显式选择 timeout fallback／禁用，与方法 `[Timeout]`（显式数值单位为秒）及上游 deadline 分开。按 [RPC 语义](public-rpc-semantics.md)，迟到更新不重设已发调用或 retry 预算；只给后续合格逻辑调用新代次。`[Idempotent]`、`[NonCancellable]` 等生成式调用约束沿同一 contract 索引，不计入 Builder 签名数。
- Retry 默认关闭；启用普通策略后 `MaxAttempts=3`（含首次，`1..10`）、初始 backoff `50 ms`、最大 `200 ms`、jitter `0.2`（`0..1`；初始延迟可为 0，不得为负，最大不得低于初始）。Breaker 的最小样本 `20`（`1..1024`）、失败比例 `0.5`（`(0,1]`）、采样 `30 s`、Open `10 s`、HalfOpen `1` 次（两段时长、次数均正）；它不是 Retry 上限。保留按原尝试 owner 报告，即使策略中途替换。来源：[Retry 验证](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkRetryOptions.cs#L10-L34)、[Breaker 验证](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkCircuitBreakerOptions.cs#L4-L58)、[Retry 捕获用例](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Client/SharpLinkClientRuntimeRetryPolicyTests.cs#L113-L173)。
- Client 发 Ping、Server 定时检查，两端 interval／inactivity timeout 初始均 `10 s/30 s`，均为正且 timeout>interval；不要把 Client 的 live heartbeat 能力解释为也更新 Server。重连基础延迟、抖动和 Ready 的区别复用 [重连策略](client-reconnect-policy.md#current-state--compatibility-matrix)。来源：[Client Builder](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpClientBuilder.cs#L21-L24)、[Server Builder](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Server/SharpLinkServerBuilder.cs#L18-L19)、[live heartbeat 合同](control-plane-results.md#live-client-heartbeat)。

## f06: Server 活跃 RPC、连接/握手与业务 admission

**生效阶段：**Build 给初值；连接/握手在各自 acquisition 读 live target，活跃 RPC 在新槽位 acquisition 读目标，业务 Request 捕获 program。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Server Builder：`UseAdmissionControl`、`UseConnectionAdmission`。拨号端反向服务：`UsePeerAdmissionControl`，按物理连接配置。两端都可用 `UsePeerInboundConcurrency` 在构建时设置[按认证身份聚合的并发上限](peer-rpc.md#限制每个对端的入站并发)。 |
| Options/Policy 实例属性 | `SharpLinkFlowControlOptions`：`MaxConcurrentCallsPerConnection`、`MaxConcurrentCallsPerServer`、`MaxConcurrentDecodesPerServer`、`MaxDecodedBytesInFlightPerServer`、`MaxPreAdmissionStreamBytesPerServer`、`MaxRetainedCompressedBytesPerServer`；`SharpLinkConnectionAdmissionOptions`（全部 2 项）；`SharpLinkAdmissionControlOptions`（全部 5 项）；`SharpLinkAdmissionRuleOptions`（全部 1 项）；`SharpLinkPartitionAdmissionOptions`（全部 2 项）；`SharpLinkConcurrencyLimitOptions`（全部 1 项）；`SharpLinkFixedWindowLimitOptions`（全部 3 项）；`SharpLinkTokenBucketLimitOptions`（全部 3 项）；`SharpLinkSlidingWindowLimitOptions`（全部 3 项） |
| 在线能力接口 | `ISharpLinkServerCallCapacityControl`、`ISharpLinkServerConnectionAdmissionControl`、`ISharpLinkServerAdmissionControl` |

- 保留四个独立预算域，不以协商表为接口。连接/握手初值及明确 `0` 含义见 [接入控制](admission-control.md#连接与握手边界)：仅 handshake 的显式 0 取消独立上限，非无限连接。活跃 RPC 用 [`UpdateCallCapacity`](limits-and-tuning.md#flow-control-默认值) 发布完整连接/Server 目标，不抢占原调用，原连接排空后恢复。已有 [1→3→1 用例](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Server/ServerCallCapacityRuntimeUpdateTests.cs#L61-L98)；不将阈值改变误写为调整协议或内存表大小。
- 业务 admission 的 root queue 默认 `0` 不等同无界；继续按 count、bytes、`TimeSpan` 和 deadline 同时限制等待。`QueueOneWayCalls` 默认 false。Partition 默认 `1024`、idle `5 min`；计数是 per namespace 而非每连接。Limiter 的 `PermitLimit/TokenLimit/TokensPerPeriod` 要求正值；原规则与 staged transition 权限详见 [在线 admission](admission-control.md#运行时启用更新和停用) 和 [Result 合同](control-plane-results.md#live-business-admission)。参考 [Options/校验](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Server/Admission/SharpLinkAdmissionControlOptions.cs#L4-L91)、[Queue 字段](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Server/Admission/SharpLinkAdmissionControlOptions.cs#L283-L301)。
- 解码并发、retained compressed bytes、decoded bytes in flight、pre-admission stream bytes 为独立 Build 资源边界，采用 [四项预算表](limits-and-tuning.md#compression)。这些值本身不经 wire 协商，也不随业务 admission 规则发布而变。固定内部容量与资源回落由 [#1213](https://github.com/SunSi12138/SharpLink/issues/1213) 另审。

## f07: 生成期 Codec、协商压缩与发送策略

**生效阶段：**生成器/Contract 建 Codec 图；Build 固定 provider descriptor；handshake 选 binding；本地策略按下一帧，远端期望按独立发布/ACK。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseRequestCompressionPolicy`；Server Builder：`UseResponseCompressionPolicy` |
| Options/Policy 实例属性 | `SharpLinkCompressionOptions`（全部 1 项）；`SharpLinkCompressionSendPolicy`（全部 4 项） |
| 在线能力接口 | `ISharpLinkClientRequestCompressionControl`、`ISharpLinkClientResponseCompressionPreferenceControl`、`ISharpLinkServerResponseCompressionControl` |

- 沿 [Codec 与 SharpPack 合同](contracts-and-codecs.md#自定义-codec)、[生成式迁移](unsafe-blit-3.0-migration.md) 保留编译期配置与 standalone 的实现选择；不恢复已移除的 Builder `UseSerializer`、`AddCodec` 或 `UseCodecResolver`。provider 列表/descriptor 快照化，但不把应用提供的 provider 视为深克隆；动态模块所有权仍按原合同。
- 默认 provider 列表为空，不能凭发送策略 `Enabled=true` 发送未协商压缩。发送策略默认阈值 `1024 B`、至少节省 `64 B` 且 `0.05`，适用于已有 negotiated provider。两个字节阈值合法为非负，比例为 `0..1`；`0` 不使膨胀的压缩结果可发。见[阈值校验与读取](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Runtime/Compression/CompressionSendPolicyState.cs#L25-L57)。阈值设置不添加 provider；远端 response preference 不是本地下一帧策略的另一名字，等待取消也未必回滚已发布意图。来源：[发送策略字段](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Abstractions/SharpLinkCompressionSendPolicy.cs#L3-L20)、[协商与上限](limits-and-tuning.md#compression)、[远端偏好合同](control-plane-results.md#remote-response-compression-preference)。

## f08: Hosting、服务生命周期、认证与错误策略

**生效阶段：**DI 注册同步配置 builder；HostedService Start 负责 Build/Start；认证与身份归连接 handshake；服务工厂按配置的生命周期执行。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseAuthenticator`、`AddService<TContract>`、`UsePeerAuthenticator`；Server Builder：`AddService<TContract>`、`EnablePeerRpc`、`UsePeerAuthenticator`、`OnPeerConnected`、`AllowUnauthenticated`、`AllowUnencrypted`、`DisableAutomaticServiceRegistration`、`EnableDetailedErrors`、`EnableService`、`ExcludeService`、`ReplaceService` ×2、`RequireAuthentication`、`UseAuthenticator`、`UseExceptionMapper`、`UseServiceProvider`、`UseTls`；Hosting 扩展：`AddSharpLinkServer`、`AddSharpLinkClient`、`AddSharpLinkMultiClusterClient` |
| Options/Policy 实例属性 | — |
| 在线能力接口 | — |

- [Peer RPC](rfc/4.0/RFC-002-peer-rpc.md) 由双方协商。监听端启用 Peer 或调用 `AddService` 后关闭自动服务注册。拨号端通过服务端包的扩展显式公开回调服务。4.1 的 `OnPeerConnected` 只保留返回 `ValueTask` 的通知回调，见[迁移指南](migration.md)。两端传入的实例由应用持有。反向认证由拨号端验证监听端凭据，正向身份不自动授予反向调用权限。
- 保留 Hosting 的三入口；实例复用、预注册错误、Readiness、Startup、服务与根 provider 所有权以 [Hosting](hosting-and-services.md) 为准。显式 `UseServiceProvider` 优先，Host 仅在未指定时补充；不用一个可变全局 provider 跨调用/连接替换既有 scope。
- 保留 `UseAuthenticator`、服务注册覆盖、`UseExceptionMapper`、`EnableDetailedErrors`、`UseTls` 以及明确的认证／加密策略入口，不把它们合并为同一个设置。地址和 bind 的 owner 见 F03；当前安全默认、认证负载／错误边界以 [安全合同](security.md) 为准。是否改变任何安全默认或公开例外另由 [#1215](https://github.com/SunSi12138/SharpLink/issues/1215) 裁决；此处不改变、不扩大范围。
- 证据：[重复注册和不兼容 factory builder](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.UnitTests/Hosting/HostingBuilderRegistrationTests.cs#L90-L154)、[已有真实 DI/lifetime 验证](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/test/SharpLink.IntegrationTests/EnterpriseHostingIntegrationTests.cs#L7-L108)。外部容器与 factory 内部行为不宣称可冻结或已逐个验证。

## f09: 拦截器、调用上下文与 Proxy 选项

**生效阶段**为构建时注册、创建代理时选择策略、每端按调用捕获一次。拦截器和代理选项可独立配置。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | 两端 Builder 均提供 `AddInterceptor(ISharpLinkInterceptor)` 与 `AddInterceptor(SharpLinkInterceptorRegistration)`。两端的 `AddPeerInterceptor` 提供相同的两个重载，监听端配置反向客户端，拨号端配置反向服务。 |
| 代理选项 | `RpcProxyOptions` 包含 `Metadata`、`BalancePreparedEndpoints`、`RequireExplicitPreparation`、`AutoPrepareNewConnections` 和 [`WaitForReconnect`](client-reconnect-policy.md#等待替代连接)。 |
| 在线能力 | 两端共用的 `ISharpLinkInterceptorReplacementControl` 和注册表发现能力 `ISharpLinkTypedInterceptorRegistryProvider`。 |

- 每个调用方向独立维护一条有序链。反向管道在构建时配置。`TryReplaceInterceptors` 按整链替换，包括移除现有的逐消息项和停用项。要保留其他项，通过 `ISharpLinkTypedInterceptorRegistryProvider.TypedInterceptors` 获取注册表按 ID 编辑。详见[生命周期与调用快照](configuration-lifetimes.md#三逻辑调用及物理尝试)和[整链替换结果](control-plane-results.md#live-replacement-of-the-original-interceptor-chain)。旧版双链的历史资料见 [#1254](https://github.com/SunSi12138/SharpLink/pull/1254)。
- 默认代理按需绑定，严格代理禁止调用时补做绑定。均衡代理可在首次成功准备后跟踪新连接，`AutoPrepareNewConnections` 要求同时启用 `BalancePreparedEndpoints`。`WaitForReconnect` 默认关闭，仅适用于自动绑定。等待使用原调用预算，已经发出的请求不会重放。代理请求元数据独立保留。详见[代理和准备](calls-and-streaming.md#获取代理与首次调用)。
- 嵌套调用默认显式传父期限。Peer RPC 可选择[自动继承剩余时间](peer-rpc.md#让重入调用共享截止时间)。服务端通过注入的 `SharpLinkCallContextValue` 写响应元数据，客户端用 `next.Observe()` 取得观察对象。详见[显式调用上下文与子调用](calls-and-streaming.md#显式调用上下文与子调用)及[响应元数据](calls-and-streaming.md#响应元数据)。

## f10: 日志、Telemetry detail、支持快照

**生效阶段：**Builder/Host 选择 logger 引用；本端策略只在既定 call/scope capture 点采用；支持快照是一次性导出。

| 归属 | 范围 |
| --- | --- |
| 配置入口 | Client Builder：`UseLoggerFactory`；Server Builder：`UseLoggerFactory`；MultiCluster Builder：`UseLoggerFactory` |
| Options/Policy 实例属性 | `SharpLinkClientSupportSnapshotOptions`（全部 4 项） |
| 在线能力接口 | `ISharpLinkTelemetryDetailControl` |

- 保留三处 `UseLoggerFactory` 的各自所有者与已有 child > coordinator > Host fallback 顺序；应用 logger/listener 不做深克隆。[Telemetry detail](control-plane-results.md#live-telemetry-detail-policy) 只改变 SharpLink 的 Basic/Detailed，不重建 OTel、listener 或日志结构，也不是 tracing 总开关。Client 在逻辑调用捕获、Server 在新 scope 读；已开始调用不重标注。来源：[模式与 Result](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Abstractions/SharpLinkTelemetryDetailPolicy.cs#L3-L30)、[多集群 logger 优先级](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkMultiClusterClientBuilder.cs#L163-L171)。
- 支持快照的 defaults 为 `32 endpoint / 64 connection / 256 KiB UTF-8 JSON / WriteIndented=true`；各上限范围分别 `1..256`、`1..512`、`4 KiB..1 MiB`，仅控制导出的边界，不增减运行连接或改变路由。来源：[快照选项](https://github.com/SunSi12138/SharpLink/blob/16496c07ac4f024e0262ef08176f072fbedcc8ba/src/SharpLink.Client/SharpLinkClientSupportSnapshot.cs#L6-L42)。既有日志与安全约束仍采用 [安全文档](security.md#日志与遥测安全)；最终组合的 feature witness 与 OTel/受控 exporter 属于 [#1194](https://github.com/SunSi12138/SharpLink/issues/1194) 的独立验收。

## 尚待裁决与验收

以下为 3.0 台账当时记录的专项归属和验收安排。原有收据仅适用于对应提交与环境。

- **F03 外部 factory 与平台结果**：框架只承诺配置回调/所有权阶段和向 OS 提交相应设置，不承诺任意外部 factory 的副作用、具体内核有效缓冲或吞吐。不同平台最终采用的值没有本台账新增实测；只在冻结候选的现有实包或平台回归范围内引用证据。
- **F01/F06/F08/F09/F10 专项边界**：池/驻留及未来公开预算归 [#1213](https://github.com/SunSi12138/SharpLink/issues/1213)；安全默认与输入约束归 [#1215](https://github.com/SunSi12138/SharpLink/issues/1215)；显式调用上下文迁移记录见 [#1258](https://github.com/SunSi12138/SharpLink/issues/1258)。F10 的 exporter/完整 feature 组合仍由发布验收承接。
- **v2.0.3 迁移和实包**：优先使用现有 [迁移文档](migration.md) 与 [API 裁决表](3.0-api-decision-ledger.md)，只在确有成员或调用差异时更新；不要用 dev 中间版本当正式边界。最终 [#805](https://github.com/SunSi12138/SharpLink/issues/805) 的实包外部编译/生成器与迁移审核、[正式 Release Gate](https://github.com/SunSi12138/SharpLink/issues/1194) 的冻结 SHA/运行证据不能由本文静态复核、已有 PR CI 或局部探针替代。
- **供 #1194 接续**：功能组合可引用 F01–F10 并记录实际显式选项、Resolved/Profile 默认、对应 owner/生效点及真实功能 witness。这里不建立、运行或缩减功能/性能/分配矩阵，不新增运行时默认或门禁。
- 阶段完成时在 [#1212](https://github.com/SunSi12138/SharpLink/issues/1212) 记录合入 SHA、保留边界、补证和延期归属，并回填 [#1194](https://github.com/SunSi12138/SharpLink/issues/1194)、[#805](https://github.com/SunSi12138/SharpLink/issues/805)、[#1200](https://github.com/SunSi12138/SharpLink/issues/1200)。台账本身不是关单或发布授权。
