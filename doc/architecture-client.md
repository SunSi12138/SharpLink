# Client 子系统架构

返回[架构总览](architecture.md)。`SharpLink.Client` 负责发起调用时的策略，包括连接选择、契约准备、超时、重试与重连。它直接依赖 Abstractions 和 [Runtime](architecture-runtime.md)。监听端发起反向调用也复用这些能力。反向服务的注册和接入由 [Server](architecture-server.md) 提供，依赖方向见[项目引用边界](project-reference-boundaries.md)。

## 实例与连接生命周期

`SharpLinkClientBuilder` 收集端点、传输、认证、调用策略和中间件配置。`Build` 校验配置并为客户端建立独立的运行时上下文。多集群入口是 `SharpLinkMultiClusterClientBuilder`，各集群维护自己的连接与契约状态。

`ConnectAsync` 建立初始物理连接并执行 [Protocol v3](protocol-v3.md) 握手。应用需要分别判断以下状态。

| 状态 | 成立条件 | 对调用的意义 |
| --- | --- | --- |
| 连接 Ready | 完成协商、认证和必需契约检查，连接可发布 | 可选服务仍可能缺失 |
| 契约已绑定 | 在该会话、该方向拿到目标版本的方法路由 | 该授权仅供对应会话使用 |
| 代理可选连接 | 代理可以使用该连接上的有效授权 | 自动均衡代理可以直接选用扩容连接上的握手授权 |
| 反向会话可用 | 监听端完成独立的反向握手并登记 `IPeerSession` | 可通过 `OnPeerConnected` 获知，可能晚于正向连接就绪 |

## 握手声明与首次调用

没有显式声明时，客户端尝试提前绑定静态清单中具有有效指纹的契约。有显式声明时使用声明列表。

| 配置 | 行为 |
| --- | --- |
| `RegisterContract<T>()` | 可选。服务暂缺时允许连接就绪 |
| `RequireContract<T>()` | 每条连接都必须满足。缺失或不兼容时报告 `FailedPrecondition`，重复的可选声明不能降低要求 |
| `DisableImplicitContractBinding()` | 关闭静态契约的隐式声明，仍允许显式声明和按需绑定 |
| `RpcProxyOptions.RequireExplicitPreparation` | 缺少可用路由时禁止该代理自动发起绑定。对应注册退出后续隐式声明，显式声明和已共享的授权仍有效 |

握手优先放入必需契约。`MaxHandshakeBindEntries` 默认 256，实际条数还要让请求和成功回执都能放进协商前可用的帧。客户端逐项核对响应。其余声明在连接发布前通过普通 Bind 控制交换处理，受协商后的帧限制。只有已由握手覆盖的契约能省去独立绑定往返。

`client.GetProxy<T>()` 可直接取得本地代理。首次调用先复用授权，缺少路由时按需准备。同一准备操作的并发等待者共享绑定工作，每个等待者独立遵守原始期限和取消令牌。延迟执行的输出流可能在第一次读取时才报告绑定失败。

客户端为每份本地契约按有符号 `MethodId` 升序分配方法下标，握手与按需绑定取得的回执也在发布前按相同顺序排列。每次发送先选择会话和代次，再用下标直接读取回执中的 8 字节 `routeId` 并核对方法 ID。若契约子集或新增方法改变了下标，则在当前回执中按方法 ID 二分查找。未获授权的方法返回 `Unimplemented`。本地下标不会写入帧，也不会跨代复用已缓存的路由 ID。

启动时可用 `WaitForContractsReadyAsync` 预热一组已在本地注册的契约。返回前会复核整组契约的当前本地注册、所有就绪连接上的远端目录，以及每个契约至少一条当前可用的固定路由。等待期间发生下架、重新注册或连接替换时，客户端会复用仍有效的授权，在原截止时间内等待并重新准备失效项。需要控制代理的连接集合时，使用 `CreateProxy<T>()` 返回的句柄执行 `PrepareAsync`，再通过 `Service` 调用。

## 统一端点拓扑

静态端点和解析器维护的动态端点都由 `EndpointTopologyEngine<TEndpoint>` 处理选择、准入、拨号预算和就绪连接发布。静态配置负责自己的端点恢复，动态解析器负责地址快照的增删替换。固定连接池复用拨号逻辑，直接选择池内连接。

1. 拓扑更新方发布候选快照。拨号完成、认证通过且必需契约满足后，新连接才能进入就绪集合。
2. 普通代理固定使用一条已准备连接。开启 `BalancePreparedEndpoints` 后，选择器只能在该代理已准备的连接中均衡，还要排除本次尝试不可用的端点。
3. 物理连接集合更新后的首次自动均衡调用，会把同一本地静态契约、同一指纹的新握手授权合并到选路快照。后续调用复用结果。严格代理和已成功手动准备的代理继续读取共享的准备结果。缺少授权时可再次准备，或启用 `AutoPrepareNewConnections` 在后台准备。
4. 断连、换址、缩容或收到 GoAway 时，退出的连接不再接收新调用。替代连接要取得自己的授权。不能把旧会话的路由或在途请求移到新会话。

端点选择、故障恢复与重试条件见[端点选择](client-endpoint-selection-policy.md)、[重连策略](client-reconnect-policy.md)和[韧性策略](resilience.md)。

## 调用与尝试

生成 Proxy 通过 `SharpLink.Abstractions.Generated.IRpcContractChannel` 进入调用路径。Client 区分一次业务调用及其每次发送尝试。只有满足重试策略的调用才可产生新尝试。Runtime 不自行重放业务请求。

一次尝试锁定物理会话、方向和方法路由。Runtime 为需要响应的调用维护待完成表与期限调度。响应、取消、单调时钟期限和断连围绕同一请求竞争完成，释放对应在途计数。调用方提前退出输出流时应释放枚举器，让取消与资源回收继续进行。

`AddInterceptor` 注册的强类型中间件可以短路、变换值或传给下游。需要观察响应时，应在调用下游前通过 `next.Observe()` 取得观察对象。标量和 ACK 完成后可读取 `ResponseHeaders`。输出流读完后可读取 `ResponseTrailers`。取得可枚举对象时流可能还没有开始传输。详见[调用与流](calls-and-streaming.md)和[拦截器](runtime-interceptors.md)。

## 动态注册与版本选择

客户端通过[可选接口 `ISharpLinkAssemblyRegistry`](dynamic-modules-and-multicluster.md#动态程序集注册) 的 `RegisterAssembly`、`ReplaceAssemblyAsync` 和 `UnregisterAssemblyAsync` 管理本地契约及代理代次。退场代次退出新调用选择，已有调用和流保留对应 Codec 与清单直到租约释放。

选择服务端候选代时，先准备普通代理或[纯 Schema 视图](schema-dynamic-client.md)，再用 `PrepareCanaryAsync(contractId, router, ct)` 在同一物理会话上取得第二组授权。多连接场景通过 `GetVersionConnections()` 逐条处理。`WatchCanary` 的通知只触发后台尝试。需要确认生效时应检查显式准备的结果。

`SharpLinkWeightedGenerationRouter.CanaryWeightPercent` 影响新请求。两代授权仍然有效时可用 `RollbackToPrimary()` 回到主代。逐连接确认 `PromoteCanaryAsync` 或 `DiscardCanaryAsync` 后，被放弃的路由需要重新取得才可使用。在途调用和长流继续使用原目标。详见[动态模块与多集群](dynamic-modules-and-multicluster.md)。

如果同一租户需要一直访问同一代，使用 `new SharpLinkStickyGenerationRouter("tenant", 5)` 按请求元数据稳定分桶。也可以用 `new SharpLinkStickyGenerationRouter("canary", requiredValue: "true")` 按指定值选择。对应的键缺失、值为空或键重复时均保留在主代。元数据只用于分流，授权仍需独立检查。

将分流策略包装为 `new SharpLinkHealthGenerationRouter(router, sampleSize: 100, failurePercent: 5)` 并把包装后的对象传给客户端，候选代每满 100 个有效样本便检查一次。至少 5 个失败时，新请求自动回到主代。可选的 `maxLatency` 将超出阈值的成功请求也计入失败，长流会计入整个流的耗时。用户取消和单向调用不计样本。检查 `IsRolledBack` 并确认恢复后，用 `Reset()` 开启新一轮观测。详见[灰度策略和采样边界](generation-lifecycle.md#choosing-a-local-policy)。

## 在线控制与排空

更新请求超时使用 `UpdateRequestTimeout`，替换中间件使用 `TryReplaceInterceptors`。检查 `SharpLinkRuntimeConfigurationUpdateResult.Succeeded` 与 `FailureCode`，区分发布冲突与实例关闭。参数错误、取消和内部故障仍可能抛出异常。详见[控制面结果](control-plane-results.md)。

计划缩容和[滚动刷新](session-refresh.md)先停止向旧连接分派新工作，双向会话还要协调反向排空。`IPeerSession.GetProxy<T>()` 始终绑定原会话，重连后需重新选择对端。`client.StopAsync()` 停止重连并使未完成调用失败。需要保留结果时应先结束业务请求，再停止客户端。监听端的宽限期与单连接排空见 [Peer RPC](peer-rpc.md)。
