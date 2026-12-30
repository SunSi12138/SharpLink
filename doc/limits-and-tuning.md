# 限制与调优

先用默认值建立基线，再改一个维度。Builder 的配置值在 Compile/Build 时复制和验证；修改原配置对象不会影响已构建实例。应用提供的 provider、logger、clock 和回调对象不做深克隆。各配置的所有者和生效点见[配置捕获和发布](configuration-lifetimes.md)。

## Protocol 默认值

| 配置 | 默认 | 约束 |
|---|---:|---|
| `MaxFramePayloadBytes` | 4 MiB | 1 KiB–64 MiB |
| `KnownPeerHandshakeFramePayloadBytes` | 1 KiB | 1 KiB 至 64 MiB，客户端确认所有目标都能接受的握手载荷预算 |
| `MaxMethodRoutesPerConnection` | 65,536 | 1 至 16,777,215，服务端按会话方向限制活动方法路由总数 |
| `RequirePortableWireProfile` | `false` | 要求 [PortableOnly](portable-wire-profile.md) 并验证可移植契约，不能与反向 RPC 组合 |
| `MaxHandshakeBindEntries` | 256 | 0–65,535，限制握手携带的契约条数与请求的方法总数 |
| `MaxMetadataBytes` | 16 KiB | 正数，分别约束认证载荷、请求元数据、响应头与输出流尾部元数据 |
| `MaxErrorMessageBytes` | 64 KiB | 正数 |
| `HandshakeTimeout` | 10 s | 正数，最大受 .NET timer 限制 |
| `MaxPendingRequestsPerConnection` | 65,536 | 2 次幂，最大 1,048,576 |
| `MaxConcurrentStreamsPerConnection` | 1,024 | 正数 |

双方协商 frame、flow-control 和 capability；实际连接使用双方都能接受的边界。提高 frame 上限会提高单请求最坏内存占用，不会自动提高吞吐。

### 握手绑定预算

[Protocol v3](protocol-v3.md) 使用 16 字节固定帧头，普通 Request 载荷起始为 8 字节方法路由。客户端取本机 `MaxFramePayloadBytes` 与 `KnownPeerHandshakeFramePayloadBytes` 的较小值 B，分别检查请求和成功回执，只捎带两边都能放下的连续声明前缀。对端上限未知时保持 **1 KiB** 默认预算。单独提高本机帧上限不会扩大这个窗口。

若所有目标在滚动更新和重连期间也能接受至少 64 KiB，可在客户端配置 `.UseProtocol(o => o.KnownPeerHandshakeFramePayloadBytes = 64 * 1024)`。该值只指导协商前的选取，不改变本机对外声明的帧上限。高估对端能力可能导致握手失败。调整服务端帧限制时，应同时检查旧客户端配置、动态端点和未来连接的会话配置。反向 RPC 已知物理连接协商的帧上限，反向握手直接使用该值。

| 预算 | 4.1 内建客户端的计算 |
| --- | --- |
| 条目 | 请求绑定数加反向服务摘要数不超过 `MaxHandshakeBindEntries`。请求绑定的方法总数另受同一个上限约束。 |
| 请求 | 从预算 B 中扣除基础握手实际编码长度（含凭据、压缩配置）和两个计数共 4 B。一个含 M 个方法的声明占 `51 + 16 × M` B。反向服务摘要每项 48 B，只使用剩余额度。 |
| 回执 | 从预算 B 中扣除 23 B 基础响应、最多 64 B 压缩配置名及 2 B 计数。一个成功回执占 `116 + 16 × M` B。 |

每个契约只有一个方法时，默认预算最多容纳 `floor(935 / 132) = 7` 个成功项。8 条回执需要预留 1,145 字节，256 条需要 33,881 字节。若双方都接受 64 KiB，且请求和条数也在预算内，这 256 个契约可随握手完成绑定，无需单独 Bind。凭据较大时请求一侧可能先放不下。框架保留原凭据和声明的帧上限，基础握手本身仍须符合双方限制。没有扩展时整段省略。

必需契约排在可选契约之前。超出预算的前向声明在协商完成后、连接 Ready 前按协商帧上限处理，远端清单缺少的可选契约可跳过。将 `MaxHandshakeBindEntries` 设为 0 可让本端不捎带声明，但配置同样约束接收端解码，不能假定对端会预知本地更小的限制。仅需关闭静态契约隐式声明时，用 `DisableImplicitContractBinding()`。调整声明数量时也应评估额外 Bind 往返对 `HandshakeTimeout` 的影响。

双方协商[握手补绑窗口](protocol-v3.md#握手补绑窗口)时，每批最多 8 个契约，请求和预计成功回执各不超过 2 KiB（含帧头）。每批最多等待 5 秒，同时受剩余握手时间限制。例如，128 个单方法契约均为可选且都在远端清单内，前 7 个随握手完成，其余 121 个可分 16 批发送。实际上限还受方法数量、必需项分组和队列背压影响。可参阅[真实 TCP 分批回执测试](../test/SharpLink.UnitTests/Protocol/ProtocolV3BindingCapacityTests.Window.cs)。

独立 Bind 和 BindAck 使用普通发送队列。发送方同时检查协商帧上限和空队列中一帧可用的容量。反向 RPC 还要检查物理连接的发送队列。握手请求和响应使用控制队列，按上表的握手预算处理。

连接进入排空后，4.1 服务端仍校验在途 Bind 和 Release，处理合法的 Release，停止授予新路由。GoAway 发送前仍能回复的 Bind 会收到 `Unavailable`。开始发送 GoAway 时，服务端封闭回执入口，等待已登记的 BindAck 在原有 5 秒发送预算内写出。超时无法确认写出结果时会断开连接。封闭后才到达的 Bind 不再收到回执。4.0 客户端在这种交错下可能一直等到自身绑定超时。见[回执与 GoAway 顺序测试](../test/SharpLink.UnitTests/Runtime/ServerControlReplyTests.cs)。

当 `MaxSendQueueBytes` 为 32 KiB 时，普通队列最多容纳 24,576 字节，含 16 字节帧头。即使协商载荷上限为 4 MiB，客户端的独立 Bind 请求也最多携带 1,532 个方法签名，服务端的独立回执最多携带 1,527 条路由。低于 32 KiB 的队列在空闲时允许一帧超过队列预算，协商载荷上限仍然有效。

客户端发现带签名的补绑请求无法发送时，会跳过可选声明。服务端发现回执无法发送时，会在分配路由前返回 `Full`。这两种情况下，可选声明不阻止连接就绪，必需声明会使连接以 `FailedPrecondition` 失败。

每个服务方向的会话绑定表最多 1,024 个绑定槽，活动方法路由总数默认最多 65,536。服务端可通过 `MaxMethodRoutesPerConnection` 将其提高至 16,777,215。路由按需分配，活跃路由和已退休槽位的代次记录均会消耗内存。提高上限前应按并发会话数评估内存预算。单份 BindAck 仍最多包含 65,536 条路由，并须放入协商后的帧。排空中的旧绑定仍占槽。正常准备遇到绑定槽、方法路由、帧大小或发送队列容量限制时检查 `ResourceExhausted` 的 `PreparedBindingCapacity` 明细。握手必需契约未满足时连接无法进入 Ready。这些限制与单个握手的条目上限和业务请求 pending 表分开计量。

计算依据见[客户端选取逻辑](../src/SharpLink.Client/SharpLinkClient.HandshakeBindings.cs)、[握手扩展编码](../src/SharpLink.Runtime/ProtocolV3/HandshakeOffer.cs)、[多声明与路由容量用例](../test/SharpLink.UnitTests/Protocol/ProtocolV3BindingCapacityTests.cs)和[握手集成用例](../test/SharpLink.IntegrationTests/ProtocolV3HandshakeBindingTests.cs)。

### 完整契约清单的容量

服务端在协商了契约清单后发送完整快照。清单包含服务端发布的全部契约，调整客户端的 `MaxHandshakeBindEntries` 或关闭隐式绑定不会缩小这张清单。设契约数为 C，载荷占 `12 + 24 × C` 字节，连同帧头占 `28 + 24 × C` 字节。

- 协商载荷为 1 KiB 时，42 条占 1,020 字节，43 条占 1,044 字节，超过单帧上限。
- 发送队列为 32 KiB 时，普通队列的 24,576 字节最多容纳 1,022 条。低于 32 KiB 的队列仍适用空队列允许单帧超额的规则。

4.1 服务端在认证通过后检查这两项容量。初始清单放不下时，握手以 `ResourceExhausted` 失败。如果在握手成功响应和初始清单入队之间新增了服务，服务端会再次核对，无法发送时通过 GoAway 告知该连接。4.1 客户端在等待初始清单或补绑时会保留这个失败原因。4.0 客户端在这一时段可能只报告协议或连接错误。

连接就绪后，动态更新按物理连接分别发布。队列暂满时，该连接最多等待 5 秒入队，期间的后续更新合并为最新快照。清单超过容量或等待超时，服务端向该连接发送 `ResourceExhausted` 的 GoAway 并停止接收新调用。若控制帧也无法发出，连接会关闭。其他连接仍可收到本代更新。发布新服务前应按预计总契约数检查最小协商帧和服务端队列，重复重连无法消除永久超限。见[真实连接容量用例](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.ManifestCapacity.cs)。

清单失败触发退役时，服务端另给 5 秒完成 GoAway 发送。已经入队的初始清单会先写出。物理发送泵选中 GoAway 后，会跳过同方向尚未选中的动态清单并归还队列额度。已选中的批次与另一方向的清单不受影响。对于双向 Peer，这段时间还包括等待反向在途调用和已接收的正向单向调用结束，反向认证尚未完成时也会等待正向单向调用。超时会强制断开连接。并发停机共用同一次 GoAway，原有停机期限仍然生效。见[双向 Peer 与初始清单退役用例](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.ManifestPeerRetirement.cs)。

## Flow control 默认值

| 配置 | 默认 |
|---|---:|
| `StreamReceiveWindowBytes` | 1 MiB |
| `ConnectionReceiveWindowBytes` | 16 MiB |
| `MaxPreCreditSerializedBytes` | 4 MiB |
| `MaxConcurrentCallsPerConnection` | 1,024 |
| `MaxConcurrentCallsPerServer` | 65,536 |
| `MaxSendQueueBytes` | LowLatency 1 MiB / Balanced 8 MiB / Throughput 32 MiB |

`ConnectionReceiveWindowBytes` 是 protocol/wire flow-control credit；`MaxPreCreditSerializedBytes` 是**独立的本地 process-memory admission**，只保护无法在序列化前得到 exact encoded size 的 streaming fallback。它不会写入 handshake、不会修改 peer-visible receive window，也不会随 configured/negotiated connection window 自动变化。

`MaxPreCreditSerializedBytes` 的精确定义是 **byte-owner/admission budget**，不是所有长期存活 serialized writer 的 aggregate cap。一个已经进入有界 FIFO 的 budget waiter 本身已经持有完整 serialized writer，因此 waiter backing 需要单独计入总内存 envelope。令 `B = MaxPreCreditSerializedBytes`、`F = negotiated max-frame payload`、`S = max concurrent streams`，当前 waiter 上限为：

```text
W = min(S, max(1, floor(B / F)))
```

在合法 frame-size 约束下，owner payload 最多为 `max(B, F)`（`B < F` 时允许一个合法 oversized item 作为 sole owner），queued waiter payload 最多为 `W * F`。因此该 subsystem 的长期 serialized **payload** 硬上界是：

```text
aggregateSerializedPayload <= max(B, F) + W * F
```

这个公式不包含 frame/header、buffer-pool capacity rounding 等额外开销。默认 `B = F = 4 MiB` 且 `W = 1`，所以默认 aggregate serialized-payload envelope 最多约 **8 MiB**，而不是 4 MiB。相同大小的 64 KiB / 1 MiB starvation 表通常明显低于该最坏混合大小上界；混合大小回归测试覆盖了 owners 填满 4 MiB budget、同时保留一个接近 max-frame 的 serialized waiter 的情况。

`MaxPreCreditSerializedBytes` 默认固定为 4 MiB。这个值等于默认 `MaxFramePayloadBytes`：在默认 protocol 配置下，一个最大合法 unsized item 可以正常占用 owner budget，而 starved receiver 又不能把 owner/admission bytes 放大到默认 16 MiB connection window。Phase 0 的 7950X starved-memory A/B 显示 128 × 1 MiB unsized streams 在有界 admission 下 retained working-set/private-memory 可大幅下降；同时 immediate-credit fast path 不进入该预算，因此没有必要用更大的 wire window 作为本地内存默认值。该默认值也不随 performance profile 隐式变化。

显式调优时，把这两个资源分开考虑：

- 要改变网络在途/peer-visible credit，调 `ConnectionReceiveWindowBytes`；
- 要改变本地“已序列化、正在等 credit”的 byte-owner/admission budget，调 `MaxPreCreditSerializedBytes`，并按上面的 aggregate 公式同时评估 bounded waiter backing。

本地 budget 可以小于或大于 connection window。小于合法 max-frame payload 时，单个合法 oversized item 仍允许作为 sole owner 临时借用预算，避免永久等待；同时 waiter 数由 configured budget、negotiated max-frame payload 和 concurrent-stream limit 内部推导并保持有界。不要为了放宽本地 pre-credit memory admission 去扩大 wire receive window，也不要为了收紧 wire flow control 被迫压低本地 budget。

Connection window 不得小于 stream window。窗口过小会增加 WindowUpdate 和等待，过大会放大每连接在途内存。

`MaxSendQueueBytes` 约束**每个 Session 已取得发送额度的编码帧字节数**，包含帧头，从预留计到 flush 或排空归还。发送泵为响应和协议进度分别留出空间。队列上限记为 Q，两份预留各记为 R，按整数字节向下取整。

| 队列上限 Q | 普通连接的每份预留 R | 启用 Peer 的连接及其反向会话的每份预留 R |
| --- | --- | --- |
| 小于 256 B | 0，保留 4.0 的极小队列装帧行为 | `Q / 4` |
| 256 B 至 32 KiB 以下 | `Q / 8` | `min(Q / 4, 4096)` |
| 至少 32 KiB | `clamp(Q / 512, 4096, 65536)` | 同普通连接 |

例如 16 KiB 的普通连接为回包和控制帧各留 2 KiB，启用 Peer 时各留 4 KiB。以下为各类帧入队后的总占用上限。

| 发送类型 | 允许的总占用 | Balanced 默认 8 MiB 示例 |
| --- | --- | --- |
| `Request`、`BulkStream` | Q − 2R | 8 MiB − 32 KiB |
| `UnaryResponse` | Q − R | 8 MiB − 16 KiB |
| `Control`（含 `WindowUpdate`） | Q | 8 MiB |

[发送泵](../src/SharpLink.Runtime/RpcSession.SendPump.cs)的[各优先级](../src/SharpLink.Runtime/RpcSession.SendPump.Lanes.cs)共享同一计数，表中额度不能相加。优先级仍须遵守同一请求的顺序，例如取消跟在对应请求之后、流结束跟在同流数据之后。普通请求的发送额度不足时，返回 `ResourceExhausted`（`send_queue_capacity`）。有些发送路径会等待额度，例如服务端响应；等待期间已编码的帧仍占用自己的缓冲区，但不计入这项额度。调低队列值时，要同时看等待响应的数量、缓冲区实际容量以及连接和服务器的调用上限，不能把这项配置当作发送总内存上限。

发送占用归零时，可单独接纳一个超过队列上限的控制帧。Q 低于 32 KiB 时，请求、流数据和回包也保留 4.0 的单帧例外，空队列可接纳一个超过该类额度甚至超过 Q 的合法帧。Q 达到 32 KiB 后，这三类帧超过各自额度就会被拒绝。协议帧长上限始终生效。预留不足以容纳一个完整帧、单个大帧用掉预留或底层传输停滞时，预留无法保证立即发出。

本地消费流数据后，如果发送队列已放不下 `WindowUpdate`，运行时会保留该帧并异步等待入队。每个会话最多允许 `MaxPendingRequestsPerConnection` 个窗口更新等待，单次最多等待 30 秒。这个上限与[输入错误和取消帧的等待上限](calls-and-streaming.md#clientstreaming-与-duplex)分别计算。超过数量或时间限制会关闭会话。上述时间限制只管本地入队，无法保证底层传输在此期间完成写入。

`MaxConcurrentCallsPerConnection` 与 `MaxConcurrentCallsPerServer` 是相互独立的硬边界：调用必须同时取得连接槽位和服务器槽位。两者合法范围均为 `1..1,048,576`，初始值在 `Build()` 时验证并复制；已构建的 Client/Server 不受随后修改原 option 的影响。服务器级默认值固定为 65,536，不再根据逻辑 CPU 数量变化，因此异步等待型调用可以按容量证据显式调高，同时仍保留有界保护。

运行中可通过 [`UpdateCallCapacity(perConnection, perServer)`](control-plane-results.md#live-active-rpc-capacity) [成对发布新的 Server 活跃 RPC 上限](https://github.com/SunSi12138/SharpLink/blob/495535fe2404d0f9811923f5fc4c44eacb7d19cc/src/SharpLink.Server/SharpLinkServer.RuntimeCallCapacity.cs#L5-L21)。同一条已建立连接上的后续调用也按新上限取得槽位，不需要重连。缩容不会中断已获准的调用；任一适用上限已达到或超过时拒绝新调用，随着旧调用完成，两项用量都低于各自上限后，同一连接可继续接纳。见[同一连接 1→3→1 的定向用例](https://github.com/SunSi12138/SharpLink/blob/495535fe2404d0f9811923f5fc4c44eacb7d19cc/test/SharpLink.UnitTests/Server/ServerCallCapacityRuntimeUpdateTests.cs#L61-L98)。

提高调用上限会同时放大调用状态、请求 payload、Service scope、拦截器状态、pending request 与 send queue 的最坏内存占用。生产调优应逐级验证 `MaxPendingRequestsPerConnection`、每连接调用上限、服务器调用上限、admission 和 send queue，而不是一次性全部调到硬上限。

服务器启动时会在 `LogEvents.Server.CallCapacityConfigured` 日志中记录两个实际生效值。`sharplink.resource_exhausted` 指标保留 `rpc.side`，并通过 `rpc.sharplink.resource_exhaustion_reason` 区分低基数来源：

- `server_call_capacity`
- `per_connection_call_capacity`
- `admission_concurrency`
- `admission_queue`
- `prepared_binding_capacity`
- `pending_request_capacity`
- `send_queue_capacity`

RPC 容量拒绝返回 `ResourceExhausted`；可带该 Code 作用域内的 `ushort DetailCode`。Client 按已知 detail 记录 metric 与 Activity 原因，未指定（`0`）或未知值记为 `unspecified`，不猜测 `Message`。容量拒绝不会关闭健康连接，释放槽位后同一连接可以继续调用。见[错误细节](error-details.md)。

## Session 配置生命周期与运行时更新

**Dynamic configuration 不等于 active-session renegotiation。** 当前 Session/wire-sensitive 配置在构建或 handshake 时进入一个稳定 owner；已经建立的 Session 不会因为控制面更新而逐字段切换协议、协商容量或身份状态。

| 配置 | owner / capture 点 | effective lifetime | runtime update | 对现有连接 / Session | 对未来连接 / Session |
|---|---|---|---|---|---|
| `MaxFramePayloadBytes` | Build 固定 hard ceiling；Server 在物理 Accept 时捕获 desired generation；handshake 后为 `NegotiatedSessionOptions` | Session | Server 支持 [`TryPublishDesiredSessionAsync`](session-refresh.md)；范围为 1 KiB 到 Build 时的上限 | 不原地重协商；`RollingRefresh` 可为具备能力的连接建立替代 Session，旧连接已接纳的操作继续 | `FutureOnly` 和 `RollingRefresh` 都使之后 Accept 的连接捕获新 generation |
| 其余 Protocol 限额、transport/发送结构选项 | frozen RuntimeContext、transport 或 Session 构造 | Build / Session | 不在当前 desired publication 范围内 | 不变 | 在同一运行实例上不因 desired frame 更新而变化 |
| Negotiated flow-control window limits | handshake -> `NegotiatedSessionOptions` / `StreamFlowController` | Session | 无当前热更新入口 | configured/negotiated window 不变；正常 credit consume/return/`WINDOW_UPDATE` 继续演化 | 新 Session 按其构建值及对端能力协商，不随 desired frame 上限更新 |
| `MaxPendingRequestsPerConnection` | `ClientConnection` 构造 `OutboundPendingTable` | physical Client connection | construction only | 不 live-resize active table | 新 physical connection 使用其构造快照 |
| `MaxConcurrentStreamsPerConnection` | `RpcSession` / `StreamManager` / flow-controller construction | Session | Build-only | 不 live-resize | 新 Session 使用其构建快照 |
| Compression Provider / `WireProfile` | frozen provider bindings；handshake -> negotiated `CompressionBinding` | Session | provider 配置 Build-only；本地发送策略独立 | negotiated binding 不变 | 新 Session 从各自已构建的能力协商，不读取运行时新增 provider |
| Authentication / handshake-sensitive identity | authenticator at handshake；成功 identity 存入 connection state | Connection / Session | desired frame 发布不修改认证配置 | 不替换 established identity/security context | 由新 handshake 决定新连接的 identity/context |
| `MaxConcurrentConnections` | `ServerConnectionAdmission` stable counter/lease domain + immutable target pair | Server admission lifetime | `UpdateConnectionAdmission(...)` | shrink 不 force-close 已 admitted connection | 后续 Accept acquisition 立即按新 target 判定 |
| `MaxConcurrentHandshakes` | 同一个 `ServerConnectionAdmission` handshake counter/lease domain | Server admission lifetime | `UpdateConnectionAdmission(...)` | shrink 不 cancel 已运行 handshake | 后续 handshake acquisition 立即按新 target 判定 |
| `MaxConcurrentCallsPerConnection` / `MaxConcurrentCallsPerServer` | Server 活跃 RPC 准入；后续调用取得槽位时读取当前目标 | Server 调用准入 | `UpdateCallCapacity(...)` | 同一连接立即按新目标判定后续调用；不取消已获准调用或重协商 | 后续新连接的调用也按当前目标获取槽位 |

当前 Server 的 desired-session 配置**只包含 `MaxFramePayloadBytes`**，不是通用 Session 热更新。已 Accept 但尚未完成握手的连接也使用原先捕获的配置。见[滚动刷新](session-refresh.md)中 FutureOnly、替代连接和旧工作排空的边界。

连接 admission 是独立的控制面，和 Session 协商无关。[`UpdateConnectionAdmission(...)`](control-plane-results.md#live-connection-and-handshake-admission) 对支持该能力的实现构造、验证并原子发布完整 connection/handshake target pair。已有 counters 和 leases 不变；之后的连接或握手 lease 获取分别按最新目标判断。

每次 runtime update 都按 `SharpLinkConnectionAdmissionOptions` 的安全默认和 #250 语义构造**完整 desired pair**：未显式设置 handshake bound 时仍使用 64 并在 connection bound 更低时 clamp；显式 `MaxConcurrentHandshakes = 0` 仍表示没有独立 handshake bound（effective bound 跟随 connection bound）。如果要保留一个非默认 handshake target，update callback 中应同时重新指定它。

本地 compression send threshold/allow policy 是另一个 next-message runtime subsystem，不会替换 negotiated Provider/`WireProfile`。同样，flow-control 的 credit consume/return/`WINDOW_UPDATE` 是 active protocol state evolution，不是 negotiated window configuration 热更新。

运行时发布后应检查 `SharpLinkRuntimeConfigurationUpdateResult.Succeeded` 和 `FailureCode`。会话目标使用独立的 `TryPublishDesiredSessionAsync` 结果。具体的生命周期拒绝、参数异常和可选能力见[控制面结果](control-plane-results.md)。

## 请求超时不是全局上限

`UseRequestTimeout` / `UpdateRequestTimeout` 是 Client 默认 **fallback**，不是所有方法的 ceiling。构建 Client 前须[显式选择](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/src/SharpLink.Client/SharpClientBuilder.cs#L556) `UseRequestTimeout()`（推荐 30 秒）、`UseRequestTimeout(timeout)` 或 `DisableRequestTimeout()`。例如明确将 fallback 设为 2 秒，配置为 9 秒的方法仍用 9 秒；无参 `[Timeout]` 则使用 2 秒。有效的父调用 deadline 可以进一步缩短两者；已经开始的逻辑调用不会因发布新默认而重设时间。见[方法 timeout 优先级用例](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/test/SharpLink.UnitTests/Client/SharpLinkClientRuntimeRequestTimeoutTests.cs#L80)和[逻辑调用边界](configuration-lifetimes.md#三逻辑调用及物理尝试)。

## Profile

- `LowLatency`：及时 flush、小 send queue、shared-memory 更多短 spin。
- `Balanced`：默认，适合多数服务。
- `Throughput`：更大有界 queue/ring 与批处理，允许更高尾延迟。

Profile 为相关资源提供默认值；显式配置优先。`MaxPreCreditSerializedBytes` 的 4 MiB 默认是独立本地 memory policy，不由 profile 或 wire window 派生。`UseRpcSessionFlush(size, latency)` 用字节阈值和最大等待共同限制 coalescing。

## 连接与 topology

默认代理复用可用路由，缺少路由时按需绑定。等待绑定消耗当前逻辑调用的剩余预算。高峰前可用 `WaitForContractsReadyAsync` 或代理的 `PrepareAsync` 预热。自动均衡代理可直接复用新连接的握手授权。要把缺少授权的新连接加入仍然健康的集合，可再次准备或启用 `AutoPrepareNewConnections`。详见[准备、换代与重连](public-rpc-semantics.md#4-准备换代与重连)。

- 固定单 endpoint pool：连接数范围 1–64；默认最小/最大为 1/1。若选择 `Throughput` 且未显式调用 `UseConnectionPool`，最小仍为 1，最大为 `min(Environment.ProcessorCount, 4)`。显式连接池配置优先。见[构建逻辑](https://github.com/SunSi12138/SharpLink/blob/6614a65e4c36796c1bc72f56d7a9410a592dccd6/src/SharpLink.Client/SharpClientBuilder.cs#L756-L770)与[现有测试](https://github.com/SunSi12138/SharpLink/blob/6614a65e4c36796c1bc72f56d7a9410a592dccd6/test/SharpLink.UnitTests/Client/SharpClientBuilderTests.cs#L210-L255)。
- 固定单 endpoint 的 `MaxConcurrentInitialConnections` 只限制首次建池，每批包含传输和握手。默认 1，可配 1–64，实际并发受待建连接数限制。详见[建连与回滚](resilience.md#单-endpoint-连接池)。
- 静态/动态 cluster：最多 64 endpoints。
- `MaxConnectionsPerEndpoint <= MaxConnections`。
- retiring connection 有独立预算，避免 generation churn 占满 Ready budget。
- multi-cluster 默认 16 slots、总连接预算 64、并发连接 slot 4。

## Buffer 与 state store

每个 `SharpLinkRuntimeOptions` 的 `MaxPooledDtoSnapshotBytes` 默认 1 MiB。构建时固定为该运行时上下文中生成式精确尺寸 DTO 快照池共享的估算保留预算。负值非法，0 禁止保留。正在使用的快照不计入，不能以此估算全部在途 DTO 内存。

每个 runtime context 的 writer 池默认初始容量为 1 KiB，最多保留 512 个空闲 writer。归还时按底层数组的实际长度判断，而不是按本次写入的字节数：超过 `MaxRetainedCapacityBytes`（默认 64 KiB）的数组会交回 `ArrayPool<byte>.Shared`。池有空位时仍可保留 writer 对象，下次租用时再按该次租约所需的初始容量取数组。

64 位进程中，内置 writer 连续两次归还时的已写长度都超过下一档容量，后续逐段写入可跳过这一档。例如，前两次都写入超过 1 MiB，当前 512 KiB 的数组已满，下一次小额追加可直接申请 2 MiB。仅在当前数组为 128–512 KiB、本次申请不超过 512 字节且租约允许目标容量时启用。目标申请量最多 2 MiB。遇到随后缩小的消息，单个活跃 writer 相比普通翻倍最多多申请 1 MiB。实际数组大小由共享池决定。归还时仍按相同上限释放大数组。

默认情况下，一个 context 的空闲 writer 最多持有 512 × 64 KiB = 32 MiB 的数组容量。自定义配置须满足 `MaxPooledWriters × MaxRetainedCapacityBytes ≤ 64 MiB`。该预算不包括活跃 writer、对象开销或共享数组池保留的内存，也不是进程 RSS 上限。

State store 默认 32 stripes、每 stripe initial 8；stripe 必须是最大 1024 的 2 次幂，总 initial entry 不超过 1,048,576。提高 stripe 只在真实争用证据下进行。

关于连接建表、codec/类型池、共享数组及发布驻留验证，见[容量、驻留与内存归属](resource-capacity-and-retention.md#30-容量裁决与发布验收)。

## Compression

默认无 provider，即完全禁用。启用后默认阈值：payload 1024 B、至少节省 64 B、至少节省 5%。最多 16 个 profile；token 为 1–64 个可见 ASCII 字节且 case-sensitive。

Server 的 `SharpLinkFlowControlOptions` 还定义了四项在 Build 时固定、按整个 Server 实例计量的独立上限：

| 配置 | 默认 | 约束与计量范围 |
| --- | --- | --- |
| `MaxConcurrentDecodesPerServer` | 32 | `1..1,048,576`；同时执行的压缩解码数 |
| `MaxRetainedCompressedBytesPerServer` | 64 MiB | 正 `long` 字节数；离开读取循环后，为等待或执行延后解码而保留的压缩请求 |
| `MaxDecodedBytesInFlightPerServer` | 64 MiB | 正 `long` 字节数；在途请求仍持有的已解码载荷 |
| `MaxPreAdmissionStreamBytesPerServer` | 64 MiB | 正 `long` 字节数；等待 Server admission 时实际保留的客户端流帧，包括未压缩流帧 |

这些都是本地资源预算，不参与会话协商，也不替代帧长、流量窗口、发送队列或 admission 排队上限。它们不包含其他缓冲、对象开销或内存池已保留容量，因此不是总内存（RSS）上限。

## SharedMemory

每方向容量为 64 KiB–256 MiB 的 2 次幂。默认 ring：1/8/32 MiB（LowLatency/Balanced/Throughput）；默认 spin：64/8/0。生产调优必须同时观察 direct write、spill、staging、wait 和 CPU。

## Admission

排队同时受 count、bytes、delay 和 deadline 限制。partition 默认上限 1024、idle timeout 5 min。rate policy 每 scope 至多一个；多个层级可叠加。

## JSON-RPC 网关

[JSON-RPC 网关](json-rpc.md) 通过 [JsonRpcBridgeOptions](../src/SharpLink.Interop.JsonRpc/JsonRpcBridgeOptions.cs) 单独设限。默认整份 JSON 消息或批次上限为 1 MiB，深度 32，每批最多 32 个请求。每条双向连接默认并发请求上限 64，活动输出流上限 8，待完成反向请求上限 32。流窗口按项数计，默认 16 项。请求和流默认限时 2 分钟，包含准入和等待额度。元数据与凭据各有独立的 8 KiB 上限。

## 性能验证

使用 [LoadTest](loadtest.md) 固定 transport、payload、connections、concurrency、duration、profile、compression 和 admission。至少交替运行基线/候选多个进程，报告 median、范围、P50/P99、allocation 和 CPU/operation；最终数字见 [性能基线](performance.md)。
