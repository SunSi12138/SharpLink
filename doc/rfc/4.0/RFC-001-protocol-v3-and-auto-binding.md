# RFC-001：SharpLink Protocol v3 与无强制手动 Prepare（握手捎带绑定 + 短路由）

- **状态**：Verified — **GO**（已通过 [Exp 1 实测报告](./results/exp1-report.md)，2026-12-28）
- **目标版本**：SharpLink 4.0
- **关联实验**：[Exp 1](./00-experiments-plan.md#2-实验一exp-1protocol-v3-短路由-routeindex--握手捎带绑定去强制手动-prepare)
- **关联 RFC**：[RFC-002（Peer RPC）](./RFC-002-peer-rpc.md)、[RFC-003（动态能力 2.0）](./RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)

---

## 1. 背景与动机

SharpLink 3.x（Protocol v2 minor 5）已经把热路径 GC 分配压至接近物理极限（`0.00 B/RPC`），但在迈向 4.0 时暴露出三个无法在 Protocol v2 兼容范围内优雅解决的瓶颈：

1. **强制手动 `PrepareAsync` 的心智负担**：即使 3.3 引入了 `AutoPrepareNewConnections`，首次准备仍须显式调用 `PrepareAsync`；在 4.0 的 Peer RPC 与弹性多连接场景下，要求业务方在每条接入连接上手动编排 `PrepareAsync` 会严重损害开发体验。
2. **每请求 16 字节路由前缀与二级查表**：Protocol v2 的每个 `Request` 均携带 `bindingId(8B) + methodId(8B)`，小包占比高且服务端需要二级路由定位。
3. **缺少原生响应 Metadata 与队列优先级通道**：无法零成本透传响应头/尾（Response Headers/Trailers），也难以在协议层面明确区分控制/响应与大流数据优先级（这在 Peer RPC 双向互调防死锁中至关重要）。

本 RFC 借 4.0 协议大版本窗口，提出 **Protocol v3** 与 **“握手捎带绑定 + 冷路径自动兜底 + 可选启动门禁”** 机制，在 **守住 3.2/3.3 热路径 0GC 与吞吐底盘** 的前提下，彻底消除日常使用中的强制手动 `PrepareAsync`。

---

## 2. 设计原则与非目标

### 2.1 设计原则
- **默认零仪式（Zero-Ceremony）**：常规用户 `ConnectAsync()` + `CreateProxy<T>()` 即可直接发起调用，不再强制调用 `PrepareAsync`。
- **热路径零税（Zero-Tax Fast Path）**：未启用响应 Metadata、已绑定的热路径必须保持 `0 B/RPC` 额外分配，且性能 `>= 3.2/3.3`。
- **清晰不兼容边界**：Protocol v3 不兼容 Protocol v2；握手阶段版本不匹配直接以明确 `Unimplemented` 拒绝，不做降级猜测。
- **跨语言预留（Portable Wire Profile）**：协议帧与标准类型子集语言无关，不为 `.NET` 私有内存布局锁死线格式。

### 2.2 非目标
- 不支持 Protocol v2 ↔ v3 跨大版本静默互通。
- 不改变 SharpPack 紧凑位置编码模型，不为 DTO 引入 Protobuf 风格字段 Tag。

---

## 3. Protocol v3 线协议设计

### 3.1 固定帧头（16 字节，自然 8 字节对齐）

所有整数使用 little-endian：

| Offset | 长度 | 字段 | 说明 |
|---:|---:|---|---|
| 0 | 1 | `magic` | 固定 `0x8A`（与 v2 `0x89` 明确区分，首字节即快速拒绝错版本） |
| 1 | 1 | `frameType` | 已定义的 v3 帧类型 |
| 2 | 1 | `flags` | 帧标志位（见 3.2） |
| 3 | 1 | `priorityAndReserved` | 低 2 bit 为通道优先级提示（`0=Control`, `1=Response/Small`, `2=Normal`, `3=BulkStream`），高 6 bit 保留必须为 0 |
| 4 | 4 | `payloadLength` | 有符号 `int32`，`0..MaxFramePayloadBytes` |
| 8 | 8 | `requestId` | `uint64`（连接级控制帧为 0；双向分域规则见 RFC-002） |

> 注：相比 v2 的 15 字节头，v3 的 16 字节头使 `requestId` 位于 8 字节自然对齐边界（Offset 8），载荷起始位于 16 字节对齐边界，减少非对齐读写，并内嵌优先级通道提示。

### 3.2 关键标志位（`flags`）
- `Error (0x01)`：载荷为二进制错误结构。
- `Truncated (0x02)`：错误消息已在 UTF-8 边界截断（仅可与 `Error` 同用）。
- `HasTimeBudget (0x04)`：载荷前缀含剩余 `TimeSpan.Ticks`（`int64`，相对时长）。
- `HasMetadata (0x08)`：
  - 在 `Request` / `OneWayInputRequest` 上：携带请求 Metadata（同 v2）。
  - 在 `Response` / `StreamComplete` 上：**新增可选响应 Metadata（Response Headers / Trailers）**；未置位时 **0 字节、0 分配**。
- `Compressed (0x10)`：载荷已压缩（与 `Error` 互斥）。
- `Cancellable (0x20)`：调用支持远端取消。
- `OneWay (0x40)` / `HasReturn (0x80)`：交付语义标志（互斥）。

### 3.3 会话级分代路由句柄 `routeId`（8 字节替代 16 字节）

- **Protocol v2**：`Request` 前缀 = `bindingId (8B) + methodId (8B)` = **16 B**。
- **Protocol v3**：`Request` 前缀 = `routeId (uint64, 8B)` = **8 B**（立省 **8 B/请求**，且与 16 B 固定帧头组成 **24 B 完美 8 字节自然对齐**，后续 `TimeBudget (int64)` 与定长连续 span 均无非对齐开销）。
- **位域布局（Generational Handle）**：
  - **低 24 bit（`0..23`）**：`slotIndex`（路由表数组下标，单连接支持最多 `16,777,215` 条并发活跃方法路由，`0` 保留为无效；槽位释放后可立即安全复用、数组不无限膨胀）。
  - **高 40 bit（`24..63`）**：`generation`（单调递增代次，每秒换代 1,000 次也可运行数十年不回绕；其中可按需保留最高 4 bit 作路由扩展标志位）。
- **为何选 8B 而非 4B**：
  - 4B 若拆成 `16b slot + 16b gen`，超长连接高频热更新存在 65,535 次代次回绕边界且 `16+4=20 B` 破坏 8 字节对齐；
  - 8B 仅多 4 字节线开销，但直接换来**协议级永不回绕的 ABA 防护**（迟到旧帧不会误路由到复用槽位的新代次）、**24 B 8 字节对齐**，以及客户端**单条 64 位原子指令（`Volatile.Read` / `Interlocked.Exchange`）无撕裂切流**。
- **语义与查找**：
  - 每个 `routeId` 精确绑定到单个 `(contractId, methodId, methodSignatureHash, generationId)`；
  - 服务端接收 `Request` 时只需两条指令完成 **O(1) 数组直接查找 + ABA 校验**（免哈希表）：
    ```csharp
    var entry = _inboundRoutes[routeId & SlotMask];
    if (entry.Generation != (routeId >> GenerationShift))
        return RejectStaleRoute();
    ```
  - **方法级兼容演进**：绑定粒度从“整个程序集哈希锁死”下沉到“方法签名与编解码契约哈希”，允许服务端新版本（R2）在不破坏老方法的前提下**新增方法**（详见 RFC-003）。

### 3.4 握手捎带绑定（Handshake Piggyback Binding）

```text
Dialer                                         Listener
  |--- HandshakeRequest (v3, caps, auth,          |
  |      desiredContracts: [(contractId,          |
  |        methodSigHashes[])...]) -------------->|
  |                                               | 校验版本/认证/本地契约
  |                                               | 分配初始 routeId[] (uint64)
  |<-- HandshakeResponse (v3, negotiatedCaps,     |
  |      boundRoutes: [(contractId, gen,          |
  |        routeId[] | failCode)...]) ------------|
```

1. **零额外 RTT**：客户端（或 Peer）在 `Build()` 期通过 `.RegisterContract<T>()` / Source Generator 静态清单声明期望调用的契约，握手直接捎带请求绑定；`HandshakeResponse` 同步返回整张 `routeId` 映射表。
2. **部分成功与强门禁分离**：
   - 未标记 `Required` 的声明契约若远端暂未提供，握手仍成功，仅在该条目返回 `NotFound` / `Incompatible`，留待后续重绑或调用时明确报错；
   - 显式调用 `.RequireContract<T>()` 的契约若握手绑定失败，直接以 `FailedPrecondition` 拒绝建连（满足启动期 Fail-Fast 需求）。
3. **重连与扩容自动生效**：连接池扩容或断线重连建立的新物理连接，只要走完 Protocol v3 握手，立即拥有完整的 `routeId` 路由表，无需后台 `AutoPrepare` 轮询或业务重新调用 `PrepareAsync`。
4. **有界防滥用**：`HandshakeRequest` 捎带的契约与方法条目数受 `MaxHandshakeBindEntries`（默认 256）硬上限保护，超出部分自动拆为握手后的常规 `Bind` 控制帧。

### 3.5 Portable Wire Profile（跨语言标准类型子集）
Protocol v3 规范将载荷类型清晰划分为两层：
- **Portable Profile**：`bool`、`int8/16/32/64`、`uint8/16/32/64`、`float32/64`、`UTF-8 string`、`bytes`、`array`、`map`、`enum`、`struct/record`、`nullable`、`timestamp(UTC ticks/ns)`、`uuid(RFC 4122)`。
- **.NET Extension Profile**：`UnsafeBlit`（明确标注依赖宿主内存布局与 padding）、`Half`、`Int128/UInt128`、`Index`、`Range`、`DateOnly/TimeOnly` 等。
- 在握手能力位中声明是否启用 `.NET Extension`；跨语言端点（及 RFC-004）只需实现或校验 Portable Profile。

---

## 4. 无强制手动 `Prepare` 的客户端生命周期设计

### 4.1 API 体验变化（3.x → 4.0）

**3.x（强制三步）**：
```csharp
var proxy = client.CreateProxy<IOrderService>();
await client.ConnectAsync(ct);
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct); // 必须手动调用
var res = await proxy.Service.CreateAsync(req, ct);
```

**4.0（默认两步，零仪式）**：
```csharp
await client.ConnectAsync(ct); // 握手已完成已声明契约绑定
var orders = client.GetProxy<IOrderService>();
var res = await orders.CreateAsync(req, ct); // 直接调，热路径 0GC
```

**4.0 可选启动门禁（K8s Readiness / Fail-Fast 场景）**：
```csharp
builder.RequireContract<IOrderService>(); // 方式 A：握手期强校验
// 或
await client.WaitForContractsReadyAsync([typeof(IOrderService)], timeout, ct); // 方式 B：显式等待
```

### 4.2 热/冷路径分离（守住 0GC 底盘）
对于未在握手期声明、运行期才临时调用 `GetProxy<T>()` 的动态契约，以及发生换代后的新路由：

1. **热路径（99.9999% 命中）**：
   - 调用入口仅执行一次无锁 `Volatile.Read` 读取当前选中连接上的 `ContractRouteTable`（按 `localMethodSlot` 直接取 `ulong routeId`）；
   - 命中有效 `routeId` → 直接进入现有 0GC 同步发帧路径，**不创建任何额外 `async` 状态机或闭包**。
2. **冷路径（未命中时进入 `EnsureBoundAndInvokeAsync`）**：
   - 同一物理连接 + 同一契约上的多个并发首调自动合流到单个在途 `Bind` 操作（复用单次控制往返，避免惊群）；
   - 每个等待者严格遵守各自原始绝对 `Deadline` 与 `CancellationToken`（延续 `#1461` 语义），单方取消不中止同组其他等待者的 `Bind`；
   - `BindAck` 写回连接 `ContractRouteTable` 后，所有后续调用瞬间切回热路径；
   - 对 **同步返回 `IAsyncEnumerable<T>` 的 ServerStreaming/Duplex**：首调延迟到第一次 `MoveNextAsync()` 时走冷路径自动绑定，不破坏同步创建迭代器的 API 形态。

---

## 5. 可选响应 Metadata（Response Headers / Trailers）

- **启用方式**：服务端通过 `SharpLinkCallContextValue` 的可选写入接口设置响应头/尾（仅在写入时按需分配/复用有界缓冲）；客户端在需要读取响应 Metadata 时使用带上下文接收的重载或拦截器观察。
- **未启用零税**：绝大多数普通 RPC 不写响应 Metadata，`HasMetadata` 位为 0，线协议 **0 额外字节**、客户端/服务端 **0 额外分配**。
- **上限与安全**：复用 `SharpLinkProtocolOptions.MaxMetadataBytes`（默认 16 KiB），超限由写端拦截并报告 `ResourceExhausted`，读端超限按 `ProtocolViolation` 断开。

---

## 6. 传输优先级通道与未来 QUIC 预留

- `SendPump` 内部队列按 3.1 的 `priority` 分层调度：`Control (0)` > `Response / Small Unary (1)` > `Normal (2)` > `BulkStream (3)`。
- 保障策略：
  - 控制帧与响应帧保留独立背压配额，绝不被大流或出站新请求饿死；
  - `ITransportConnection` 预留可选扩展接口 `IMultiLaneTransportConnection`（普通 TCP/SHM/Pipe 不实现，走零成本单流路径；未来 QUIC 可将不同优先级 lane 映射到独立 QUIC Stream）。

---

## 7. 安全、兼容性与验收标准

1. **安全**：握手捎带条目数上限、响应 Metadata 字节上限、`routeId` 槽位越界与代次失配（ABA / 已退休槽位）一律按 `ProtocolViolation` 或精确 `Unavailable` 处理，不静默路由到错误代次。
2. **验收证据（来自 Exp 1）**：
   - 全量分配门禁与 `c=1 / c=8` Unary 热路径分配 `<= 3.2/3.3` 基线；
   - `routeId` 小包吞吐/P99 持平或优于 Protocol v2；
   - 20ms RTT 下冷启动首调总耗时减少 1 RTT；
   - 16 并发冷路径合流绑定、槽位复用 ABA 拦截、短 Deadline 取消、重连零 `Unavailable` 空窗全部通过。
