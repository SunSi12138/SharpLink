# SharpLink 4.0 预研：四项独立验证实验计划

> **状态**：草案（Draft / Pre-4.0 Research Plan）  
> **基准版本**：SharpLink `3.2.0` / `dev@dfe0c166`  
> **原则**：延续 `experiments/SharpLink.Transport.Quic` 的实证纪律——在正式开启 4.0 破坏性变更分支前，用 4 个完全独立、不可打包的实验原型产出可复现数据，以实测结果而不是假设决定 4.0 最终范围。

---

## 1. 总体方法论与统一护栏

1. **项目隔离**：所有原型均位于 `experiments/` 下，**不加入主解决方案默认打包流程**，不修改 3.x 核心公开 API 与已发布包。
2. **基线守门**：凡涉及运行时核心路径的实验，必须与当前 `dev` 基线做同机、同构建配置（`Release`）、交换顺序的配对测量（至少 8 臂 `ABBAABBA` 或多轮配对），并验证现有 6 项 `allocation-budgets.json` 零回退。
3. **双运行时与 AOT 核验**：实验需明确标注 `.NET 10` / `.NET 11` JIT 与 `NativeAOT` 的适用边界，禁止把仅 JIT 可用的特性包装成全平台能力。
4. **安全与失败闭环**：所有实验均须覆盖恶意/畸形输入、超时/取消、背压满载与优雅排空，确认物理资源与对象引用归零。
5. **去留标准（Go / Hold / Drop）**：每个实验结束都必须给出明确结论：
   - **Go**：收益显著、无不可接受回退，纳入 4.0 核心或官方扩展包；
   - **Hold**：特定场景有优势但存在未解短板，保留在实验态或调整方案复测；
   - **Drop**：复杂度/风险超过收益，明确否决并归档证据。

---

## 2. 实验一（Exp 1）：Protocol v3 分代短路由 `routeId`（8B）+ 握手捎带绑定（去强制手动 Prepare）

- **关联 RFC**：[RFC-001-protocol-v3-and-auto-binding.md](./RFC-001-protocol-v3-and-auto-binding.md)
- **拟建目录**：`experiments/SharpLink.V4.ProtocolV3Probe`
- **要回答的核心问题**：
  1. 用 8 字节会话级分代句柄 `routeId`（`uint64`：`[40-bit generation | 24-bit slotIndex]`）替代 16 字节 `bindingId(8B) + methodId(8B)`（保持 `16+8=24 B` 完美 8 字节对齐），并将服务端查表改为 O(1) 数组直查 + 协议级 ABA 校验，在小包 Unary 与高并发（`c=1 / c=16 / c=32`）下能带来多少吞吐、P99 与 CPU 收益？
  2. 在 `HandshakeRequest` 捎带静态声明的契约清单、`HandshakeResponse` 直接返回绑定表（0 额外 RTT），加上未声明契约的“热/冷分离自动 `Bind`”，是否能**彻底去掉强制手动 `PrepareAsync`**，同时让热路径保持 `0.00 B/RPC`？

### 2.1 对照组与实验组
| 组别 | 说明 |
|---|---|
| **Control（3.x 基线）** | Protocol v2（16 B 路由前缀 + 二级查表）+ 显式 `ConnectAsync` → `PrepareAsync` |
| **Variant A（握手捎带 + 8B 分代 `routeId`）** | Protocol v3（8 B `routeId` 数组索引 + 代次防 ABA，24 B 对齐）+ `Handshake` 捎带静态契约表，拿代理直接调用 |
| **Variant B（冷路径自动绑定）** | 运行期临时 `CreateProxy<T>()`（未在握手声明），首调触发并发合流 `Bind`，后续全走热路径 |

### 2.2 测量矩阵与用例
1. **冷启动首调延迟**：`ConnectAsync + 首次 Unary` 总耗时（TCP Loopback & `netem 20ms` 单向延迟，预期节省 1 个完整 RTT）。
2. **稳态分配（`c=1` 与 `c=8`）**：复用 `GC.GetTotalAllocatedBytes(true)` 物理排空口径，对比 Unary Plain / Meter / Deadline / Typed 路径，核验 `Variant A/B` 热路径分配增量。
3. **吞吐与尾延迟（8 臂 `ABBAABBA`）**：`int -> int` 小包与 `64 B` 载荷在 `c=1 / c=16 / c=32` 下的 QPS、P50、P99、CPU ticks。
4. **边界与竞态验证**：
   - 16 个并发调用方同时触发未绑定契约首调：全连接只发 **1 次** `Bind` 控制帧，全部调用共享绑定结果并严格遵守各自绝对 `Deadline`（对齐 `#1461`）；
   - 握手声明不兼容契约时，`.RequireContract<T>()` 在建连阶段即以明确 `FailedPrecondition` 拒绝；
   - 重连 / 扩容新连接在握手结束瞬间即可接流量，零 `Unavailable` 空窗；
   - 可选响应 Metadata 关闭时确认 **0 B 线开销、0 B GC 分配**。

### 2.3 Go / No-Go 门槛
- **Go 条件**：热路径分配增量为 `0 B/RPC`；`c=1` 与 `c=32` 吞吐不低于基线且 `routeId` 小包 CPU/延迟持平或更优；20ms RTT 下冷启动首调显著少 1 RTT；并发首调合流、槽位复用 ABA 拦截与短 Deadline 取消测试 100% 通过。

---

## 3. 实验二（Exp 2）：Peer RPC 对称会话与双向互调防死锁验证

- **关联 RFC**：[RFC-002-peer-rpc.md](./RFC-002-peer-rpc.md)
- **拟建目录**：`experiments/SharpLink.V4.PeerRpcProbe`
- **要回答的核心问题**：
  1. 在同一物理连接上启用双向对等调用（Dialer 奇数 RequestId，Listener 偶数 RequestId），单向普通 Client/Server 模式能否做到 **0% 性能与分配回退**？
  2. 在高并发双向互调（A 调 B、B 回调 A）、混跑 64 KiB 大流和人为慢消费/满发送队列的极端压力下，**优先级分层（`Control / Response > Outbound Request`）+ Admission 与 Response 解耦** 能否做到 **零死锁、零心跳饥饿**？

### 3.1 测试场景
1. **单向零税回归**：开启/关闭 Peer 能力的同构单向 Unary & Streaming 对比（8 臂 `ABBAABBA` + 分配检查）。
2. **对称功能冒烟**：Dialer 连接 Listener 后，Listener 通过 `OnPeerConnected(IPeerSession)` 反向调用 Dialer 的 Unary、ServerStreaming、ClientStreaming、Duplex、OneWay 契约；验证双向取消、双向超时、双向认证（互认凭据）。
3. **重入互调死锁混沌压测（核心）**：
   - 配置严格小并发上限（例如服务端 Admission 并发=4，发送队列上限=64 KiB）；
   - A 以并发 16 调 B，B 在业务处理器内同步/异步反向调用 A（深度 2~3 层），同时叠加双向 64 KiB 流式负载；
   - 对比“无优先级隔离（对照组，预期复现死锁/超时）”与“Control/Response 优先 + Response 免排队（实验组，要求 0 死锁且全部按期完成）”。
4. **定向寻址与优雅关闭**：Listener 同时连入 10 个不同 `PeerId` 节点，定向向指定节点发反向调用并验证不串流；双端同时发起 `GoAway` 时双向在途调用安全排空、物理连接干净关闭。

### 3.2 Go / No-Go 门槛
- **Go 条件**：单向模式吞吐与分配零回退（在测量噪声内）；重入互调 + 满队列混沌压测连续 10 轮 **0 死锁、0 心跳超时、0 未释放租约**；双向同时 `GoAway` 排空 100% 干净。

---

## 4. 实验三（Exp 3）：纯数据 Schema 自省与三态消费模式横向实测

- **关联 RFC**：[RFC-003-dynamic-capabilities-v2-and-schema-introspection.md](./RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)
- **拟建目录**：`experiments/SharpLink.V4.SchemaModesBench`
- **要回答的核心问题**：
  1. 同一个服务端（只暴露纯数据 Schema Descriptor，绝不传 DLL），在消费端分别采用 **模式 1（开发期源码生成）**、**模式 2（运行期无编译泛化编解码）**、**模式 3（JIT 运行期受限本地生成进可卸载 ALC）** 时，真实性能、GC、冷启动与内存差距到底有多大？
  2. 同连接 **双代并存（R1 + R2 双 `routeId`）** 在 5%→50%→100% 切流与 0ms 回滚期间，是否真正做到零请求失败、零毛刺，以及 R1 退场后 ALC 100% 可卸载？

### 4.1 三态消费模式横向对比矩阵
统一测试载荷（3 类代表性 DTO）：
- `TinyDto`（2 个 `int` + 1 个 `long`）
- `OrderDto`（字符串 + 嵌套对象 + 10 元素列表）
- `BulkDto`（4 KiB 字节数组 + 元数据字段）

对以下 4 组跑统一指标：
| 组别 | 实现方式 | NativeAOT 兼容 |
|---|---|---|
| **Baseline** | 手写共享 Contract + Source Generator 强类型代理 | 是 |
| **Mode 1（源码生成）** | CLI 拉取 Schema → 生成 C# 源码 → Source Generator 编译 | 是 |
| **Mode 2（无编译泛化）** | 运行期读取 Schema → 通用编解码器直接读写 `SharpPack` 字节流（`JsonNode` / `DynamicRecord`） | 是 |
| **Mode 3（JIT 本地生成）** | 运行期白名单校验 Schema → 本地受限 IL 生成纯 DTO/Codec → 装入可卸载 `ALC` | 仅 JIT |

测量维度：
1. **首次发现到首调完成耗时**（冷启动/生成/编译延迟，ms）；
2. **稳态 QPS、P50、P99 与每 RPC GC 分配（B/op）**；
3. **常驻内存增量与 NativeAOT 发布体积增量**；
4. **安全对抗用例**：超深嵌套 Schema（>64 层）、超大字节 Schema、非法字段类型/循环引用、未授权访问自省端点——必须全部 fail-closed，零崩溃、零代码执行。

### 4.2 双代并存灰度与 ALC 卸载验证
- 单条 TCP 长连接持续以 `c=8` 打压 `IPricing`；
- 服务端热加载 R2（分配新 `routeId`），期间执行 `100% R1 → 90/10 → 50/50 → 异常触发 0ms 回滚 100% R1 → 恢复放量 100% R2 → 释放 R1`；
- 验收指标：全程 **0 请求失败**，切流/回滚瞬时生效，R1 释放并触发 `GC.Collect` 后其 `WeakReference<AssemblyLoadContext>` 确认已回收。

### 4.3 Go / No-Go 门槛
- **Go 条件**：Mode 1 与 Baseline 性能/分配完全一致（误差 <1%）；Mode 2 在 NativeAOT 下可零契约依赖完成端到端调用且抗畸形 Schema；通过 Mode 2 vs Mode 3 的实测性能比值明确决定 Mode 3 是否有必要作为独立 JIT 扩展包维护；双代灰度全程 0 错误且 ALC 100% 回收。

---

## 5. 实验四（Exp 4）：跨语言 JSON-RPC 2.0 双向边界适配原型

- **关联 RFC**：[RFC-004-cross-language-and-jsonrpc-interop.md](./RFC-004-cross-language-and-jsonrpc-interop.md)
- **拟建目录**：`experiments/SharpLink.V4.JsonRpcInteropProbe`
- **要回答的核心问题**：
  1. 在**不改动 SharpLink C# 业务服务一行代码、不污染二进制热路径**的前提下，外挂 JSON-RPC 2.0（over WebSocket / HTTP / stdio）+ RFC-003 Schema 驱动的桥接层，能否让 Python / Node.js 客户端用极简代码（<30 行）完成 Unary、OneWay 通知、流式推送与双向回调？
  2. 桥接层在 `System.Text.Json` + NativeAOT 下的真实吞吐、延迟开销与错误/取消映射准确度如何？

### 5.1 测试矩阵
1. **真实异构客户端互操作**：
   - **Python 3**（标准库 / `websockets`）与 **Node.js / TypeScript** 各自连接同一个未改动的 SharpLink C# 服务端；
   - 验证：
     - HTTP POST（JSON-RPC 2.0 Unary，含按名传参 `params: { ... }` 与按位传参 `params: [ ... ]`）；
     - WebSocket（JSON-RPC 2.0 Unary + 服务端通知/流式事件 + **双向 Peer 回调** + `$/cancelRequest` 取消）；
     - stdio（子进程桥接模式，验证 CLI / 工具链场景）。
2. **语义保真验证**：
   - `SharpLinkErrorCode`（`InvalidArgument`、`DeadlineExceeded`、`Unavailable`、`ResourceExhausted`、`AuthenticationExpired` 等）到 JSON-RPC 2.0 标准错误码与结构化 `data` 的无损映射；
   - 认证凭据（HTTP `Authorization` / WebSocket 握手头）透传至现有 `ISharpLinkServerAuthenticator`；
   - 服务端现有 Admission 限流器对 JSON-RPC 入口同样生效。
3. **开销基准与回归**：
   - 同机对比：原生 SharpLink 二进制客户端 vs JSON-RPC 2.0（HTTP / WebSocket）客户端的吞吐、P99 与 GC 分配；
   - 验证开启 JSON-RPC 旁路监听器对同一服务端上原生二进制客户端的吞吐/0GC 影响为 0；
   - 验证 `SharpLink.Interop.JsonRpc` 在 `PublishAot=true` 下零 trim/AOT 警告通过编译运行。

### 5.2 Go / No-Go 门槛
- **Go 条件**：Python 与 Node.js 客户端均可零 DLL、零手写二进制协议跑通全部 4 类交互（Unary / Notification / Stream / Bidirectional Callback）；NativeAOT 零警告运行；对原生二进制路径零性能与分配影响。

---

## 6. 执行顺序与里程碑衔接

```text
Exp 1 (Protocol v3 短路由 + 自动绑定)
  │
  ├──► Exp 2 (Peer RPC 双向对等 + 防死锁)     ──► 决定 4.0 核心线协议与运行时主干
  │
  └──► Exp 3 (Schema 三态消费 + 双代灰度)
         │
         └──► Exp 4 (JSON-RPC 2.0 跨语言桥接) ──► 决定 4.0/4.1 生态扩展包形态
```

1. **先跑 Exp 1 + Exp 2**：它们直接决定 Protocol v3 帧格式和对称 `RpcSession` 核心骨架，必须最先锁定数据；
2. **再跑 Exp 3**：实测 Mode 1 / Mode 2 / Mode 3 真实差距与双代灰度机制；
3. **最后跑 Exp 4**：直接复用 Exp 3 的 Schema 描述验证 Python/TS 跨语言体验；
4. 每完成一个实验，在对应 RFC 顶部更新实测结论与最终决策，再进入正式 4.0 分支拆 PR 实施。
