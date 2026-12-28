# RFC-002：Peer RPC（原生对等双向 RPC）

- **状态**：Verified — **GO**（已通过 [Exp 2 实测报告](./results/exp2-report.md)，2026-12-28）
- **目标版本**：SharpLink 4.0
- **关联路线**：[Issue #1069 `[Roadmap] SharpLink 4.0`](https://github.com/SunSi12138/SharpLink/issues/1069)
- **关联实验**：[Exp 2](./00-experiments-plan.md#3-实验二exp-2peer-rpc-对称会话与双向互调防死锁验证)
- **依赖 RFC**：[RFC-001（Protocol v3）](./RFC-001-protocol-v3-and-auto-binding.md)

---

## 1. 背景与定位

在 Protocol v2（3.x）中，RPC 方向严格绑定在传输建连角色上：只有 TCP/Pipe 的拨号方（Client）能发送 `Request`，监听方（Server）发送 `Request` 会被判为 `ProtocolViolation`。因此，当存在以下真实场景时，应用只能被迫用 Duplex Stream 手写一套脆弱的应用层多路复用回调协议：

- **NAT / 防火墙后方节点主动外连**：边缘节点、设备代理、计算 Worker 主动连向中心控制面后，中心需要随时向指定节点发起强类型 Unary / Streaming / OneWay RPC（含独立 Deadline、Cancellation、Retry、Telemetry）。
- **对等服务节点协同**：两个集群节点之间复用同一条长连接双向互调，而不必各自维护一对相反方向的物理连接。
- **动态换代与自省推送**：服务端加载新契约代次后，可直接通过反向通道通知对端，无需靠客户端拉长流轮询。

**核心目标**：将 **连接建立角色（Dialer / Listener）** 与 **RPC 调用角色（Caller / Callee）** 彻底解耦，提供原生的强类型双向对等 RPC；同时严守 [Issue #1069](https://github.com/SunSi12138/SharpLink/issues/1069) 的边界——不向 Actor Runtime、业务工作流编排或 Agent 应用层扩张，且对未启用 Peer 模式的普通 Client/Server 保持 **0 热路径成本**。

---

## 2. 架构设计：对称会话与两种寻址模型

### 2.1 运行时内核：`RpcSession` 对称化
3.x 的 `RpcSession` 底层原本就具备双向 `PipeReader` / `PipeWriter`、双向 `StreamFlowController` 和双向心跳。4.0 将其演进为对称结构，但按能力懒启用：

```text
               ┌──────────────────── Physical Transport ────────────────────┐
               │                                                            │
   Dialer      ▼                                                            ▼      Listener
┌────────────────────────────┐                                ┌────────────────────────────┐
│ OutboundPending (odd IDs)  │──────── Request (odd) ────────►│ InboundDispatch (odd IDs)  │
│ InboundDispatch (even IDs) │◄─────── Request (even) ────────│ OutboundPending (even IDs) │
│ OutboundRoutes[]           │◄────── Response / Stream ─────►│ OutboundRoutes[]           │
│ InboundRoutes[]            │◄────── Control / Priority ────►│ InboundRoutes[]            │
└────────────────────────────┘                                └────────────────────────────┘
```

- **单向零税约束**：
  - 普通 `SharpClientBuilder` 构建的会话，`InboundDispatch` 字段为 `null`（不分配服务端调度器、取消表、准入器）；
  - 普通 `SharpLinkServerBuilder` 构建的会话，`OutboundPending` 字段为 `null`（不分配 `PendingRequestTable`）；
  - 读循环仅做一次已内联的帧类型分发，单向模式保持与 3.2/3.3 相同的 0GC 与吞吐。

### 2.2 角色澄清：内核彻底对等，API 按“主动外连 / 被动监听”渐进解锁双向

> **明确回答“Peer RPC 是否去掉了 Server 和 Client 角色、单节点能否同时当服务端和客户端”**：
> - **在协议与运行时内核层：是的，彻底取消单向角色限制。** 物理连接建立后只有传输侧的 **Dialer（拨号方）** 与 **Listener（监听方）** 区别（仅决定谁连谁、谁重连及 RequestId 奇偶分域）；**任一节点都既可以注册服务（被调方），也可以拿代理发起 RPC（主调方）**。未启用另一侧能力时对应表为 `null`，保持零内存/零热路径开销。
> - **在公开 API 层：保留“外连构建器”与“监听构建器”的职责分界，避免选项混杂，但两端均可无缝解锁双向**：
>   - **原因**：`UseReconnectPolicy`、`UseLoadBalancing`、`UseEndpointResolver` 只对主动外连方有意义；`ListenOn`、`UseConnectionAdmission` 以及“从 N 个接入节点中按 `PeerId` 定向挑一个反调”只对被动监听方有意义。强行揉成一个大杂烩类会让 API 容易误配。

1. **主动外连方（`SharpLinkClientBuilder`）**：
   - 不注册本地服务时，行为就是 0 税纯 Client（支持单点/集群、负载均衡、重连，`client.GetProxy<T>()` 直接调）；
   - **只要调用 `.AddService<IWorkerControl>(impl)`**，立即解锁双向 Peer 能力——对端可通过同一条物理连接反向调用它。
2. **被动监听方（`SharpLinkServerBuilder`）**：
   - 不主动反调时，行为就是 0 税纯 Server（监听、认证、准入、`.AddService<T>(impl)`）；
   - **只要在 `OnPeerConnected(IPeerSession peer)` 或 `ISharpLinkPeerRegistry` 中按认证后的 `PeerId` / `SessionId` 拿到定向对端句柄，直接调用 `peer.GetProxy<IWorkerControl>()`**，即可精确向该物理对端发起强类型 Unary / Streaming / OneWay RPC（不跨节点误负载均衡）：
     ```csharp
     var worker = peerSession.GetProxy<IWorkerControl>();
     var status = await worker.RunTaskAsync(cmd, ct); // 精确路由到该物理对端
     ```
   - 同一 `PeerId` 若允许建立多条并行物理连接（Peer Sub-Pool），由 `IPeerEndpoint` 在该节点的连接集合内做负载均衡，而不会把流量误发到其他节点。
3. **同一进程/节点同时当服务端和客户端（Mesh / P2P 拓扑）**：
   - 既可以在**同一条物理连接上**实现双向互调（Dialer 调 Listener + Listener 反调 Dialer）；
   - 也可以在同一个节点进程里（通过共享 `SharpLinkRuntimeContext` / Hosting `AddSharpLink()`）同时运行监听端（接收他人连入）与外连端（主动连接他人），共享缓冲池、编解码器、动态程序集注册表与遥测。

---

## 3. 线协议对称规则（基于 Protocol v3）

### 3.1 RequestId 奇偶分域（零冲突、零歧义）
沿用 HTTP/2 与 QUIC 久经考验的分域规则：
- **Dialer 发起的 `Request` / `OneWayInputRequest`**：严格使用 **奇数 `requestId`**（`1, 3, 5, ...`）；
- **Listener 发起的 `Request` / `OneWayInputRequest`**：严格使用 **偶数 `requestId`**（`2, 4, 6, ...`）；
- `0` 保留给连接级控制帧（`Handshake`、`Ping`/`Pong`、`GoAway`、`Release`）。
- **收益**：
  - 任何 `Response`、`Cancel`、`StreamData`、`StreamComplete`、`WindowUpdate` 仅凭 `requestId & 1` 就能 O(1) 判定属于 `OutboundPending` 还是 `InboundDispatch`，永远不会因双端同时分配 `id=1` 产生路由混淆；
  - 抓包、日志与 `Activity` 追踪天然可区分发起方；
  - 收到对端用错奇偶性发起的新 `Request` 直接按 `ProtocolViolation` 断开。

### 3.2 对称握手与双向路由表
- `HandshakeRequest` 与 `HandshakeResponse` 均声明 `PeerBidirectionalRpc` 能力位；仅当双方都开启该能力位时才允许 Listener 发起 `Request`（单向端收到反向 `Request` 仍按 `ProtocolViolation` 拒绝）。
- 双方各自维护独立的 `InboundRoutes[]`（我暴露给对端的服务，我来分配 8B 分代 `routeId`）和 `OutboundRoutes[]`（对端暴露给我的服务，对端分配的 `routeId`）。
- 握手阶段可双向捎带契约绑定（RFC-001）：
  - Dialer 在 `HandshakeRequest` 捎带要调 Listener 的契约列表 + 自身可暴露的契约摘要；
  - Listener 在 `HandshakeResponse` 返回给 Dialer 的 `routeId[]`；若 Listener 也声明了要反调 Dialer 的契约，可在同一握手或紧随的 `Bind` 控制帧中完成绑定（0~1 RTT）。

### 3.3 对称优雅关闭（Bidirectional `GoAway`）
- 任一端均可发送 `GoAway(lastAcceptedPeerRequestId, reason)`，语义为：**“我不再接受你发来的新 Request（ID > lastAccepted），但会完成已接受的调用，并继续正常接收你对我已发出请求的 Response”**。
- **双方同时发起 `GoAway`**：两端各自停止发送新 Request，等待两个方向已接受的在途调用与流全部排空（受优雅关闭超时约束）后再关闭底层传输，确保不出现“单边提前关 socket 截断另一方向回包”的竞态。

---

## 4. 防死锁与反压隔离架构（Peer RPC 核心硬约束）

双向 RPC 最大的工程陷阱是**重入死锁**（A 调 B，B 在处理期间反调 A，同时并发打满）。RFC-002 从协议和运行时设下 **4 道硬防线**：

1. **发送泵优先级绝对隔离（RFC-001 支撑）**：
   - `Control (Ping/Pong/WindowUpdate/Cancel/GoAway)` > `Unary Response` > `Outbound Request` > `Bulk StreamData / StreamComplete`。
   - **同流 FIFO 不变量（Exp 2 实证补充）**：`StreamComplete` 必须与其所属流的 `StreamData` 共享同一优先级车道，严禁跨车道超车导致流提前截断；仅跨请求/跨流的 `Unary Response` 与 `Control` 允许超车 `BulkStream`。
   - 即使本端发送队列被出站大流或新请求占满，`Unary Response` 与 `WindowUpdate` 仍使用**独立预留配额（Progress/Response Headroom）**插队发出，绝不会因为“发不出新请求”而卡住“对端正在等我的回包”。
2. **Admission 准入与 Response / 回调解耦**：
   - 本端 `AdmissionController` 并发槽**仅限制入站新 `Request`**，绝不拦截入站 `Response` 的读取与派发；
   - 读循环收到 `Response` 直接在无阻塞路径完成对应的 `PendingCall`（绝不等待业务槽位）。
3. **重入深度与超时护栏**：
   - 业务层若发生跨端循环重入（A→B→A→B...），依靠 Protocol v3 传递的相对 `TimeBudget`（剩余截止时间沿调用链自动递减）天然兜底超时终止；
   - 同时支持可选配置 `MaxInboundConcurrentCallsPerPeer`，防止单个恶意对端打满共享服务端线程/内存资源。
4. **单向背压独立止损**：
   - 某个方向的 `StreamFlowController` 窗口耗尽时，仅阻塞该方向对应的流写入者，绝不阻塞 `ReadLoop` 读取对端发来的 `WindowUpdate` 或反向 `Response`。

---

## 5. 双向认证与最小权限安全模型

1. **显式服务暴露原则（零隐式暴露）**：
   - 任何一端只有显式注册了某契约实现，才允许对端绑定和调用；默认空服务表。
2. **双向身份互认**：
   - 推荐跨主机生产启用 **mTLS**（双方证书双向验证）+ 应用层双向握手凭据交换；
   - 双方各自产生独立的 `SharpLinkAuthenticationContext`（对 Listener 而言是“对端 Dialer 身份”，对 Dialer 而言是“所连 Listener 身份”），授权 helper（`RequireScope`、`RequireTenant`）在两个方向的服务处理器中以完全一致的 API 工作。
3. **单端可观测性与审计**：
   - `SharpLinkTelemetry` 的 `rpc.side` 继续按**本次调用的角色**标记 `client`（发起方）与 `server`（执行方），另可通过属性区分物理连接角色，保持现有 OpenTelemetry 指标与追踪仪表盘语义一致。

---

## 6. 验收标准（对应 Exp 2）

1. 单向 Client/Server 模式对比 3.2/3.3：吞吐、P99 与 GC 分配零回退。
2. 双向全形态（Unary / OneWay / ClientStream / ServerStream / Duplex / NamedStream）互调与双向取消、超时全部通过。
3. **重入死锁混沌测试**：在 `Admission=4`、`SendQueue=64 KiB`、并发 16、混跑 64 KiB 大流的极端条件下，双向重入互调连续 10 轮 **0 死锁、0 心跳超时、0 资源泄漏**。
4. 多 Peer 定向寻址隔离测试与双向同时 `GoAway` 排空测试 100% 通过。
