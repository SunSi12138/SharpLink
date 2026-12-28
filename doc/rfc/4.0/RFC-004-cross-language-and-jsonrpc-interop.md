# RFC-004：跨语言互操作与 JSON-RPC 2.0 边界适配

- **状态**：Verified — **GO**（已通过 [Exp 4 实测报告](./results/exp4-report.md)，2026-12-28）
- **目标版本**：SharpLink 4.0 / 4.1（独立可选包 `SharpLink.Interop.JsonRpc`）
- **关联实验**：[Exp 4](./00-experiments-plan.md#5-实验四exp-4跨语言-json-rpc-20-双向边界适配原型)
- **依赖 RFC**：[RFC-001（Portable Wire Profile）](./RFC-001-protocol-v3-and-auto-binding.md)、[RFC-002（Peer RPC）](./RFC-002-peer-rpc.md)、[RFC-003（Schema 自省）](./RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)

---

## 1. 背景与战略定位

SharpLink 的第一优先级始终是 **C# / .NET 原生极致性能（0GC、NativeAOT、动态热更新、Peer RPC）**。但在真实工程落地中，C# 核心集群往往需要与外部异构世界交互：
- Python（AI/算法/脚本）、TypeScript/Node.js（前端/BFF/工具链）、Go/Rust（基础设施组件）、以及各类命令行和调试工具。

如果强行把异构语言绑在 SharpLink 原生二进制线协议上，或者为了迁就文本协议去削弱 C# 热路径，都会两头不讨好。本 RFC 确立 **“内紧外松、双轨分层”** 的跨语言战略：

1. **Tier 1（近期高性价比落地）：标准 JSON-RPC 2.0 边界适配包（`SharpLink.Interop.JsonRpc`）**
   - 作为完全可选的旁路/网关扩展包挂在 SharpLink 服务上；
   - **C# 业务服务一行代码不改**，C# ↔ C# 内部继续跑 0GC 二进制 Protocol v3；
   - 外部任意语言通过成熟生态的 **JSON-RPC 2.0（HTTP / WebSocket / stdio）** 5 分钟零门槛接入，且基于 WebSocket/stdio 原生承接 **Peer RPC 双向调用**！
2. **Tier 2（长期演进预留）：Portable Wire Profile + 语言无关 Schema IR**
   - 不在 4.0 强行同时维护多套原生二进制 SDK，而是把 Protocol v3 与 Schema 规范写干净，让未来按需孵化单个 Rust/Go/TS 原生客户端时无需改动服务端协议。

---

## 2. 为什么选“边界 JSON-RPC 2.0”，而不是“二进制帧头 + JSON 载荷”？

虽然 SharpLink 已通过 `IRpcCodec<T>` / `IRpcCodecAdapter` 实现了类型与编码分离，但两种跨语言接入方式有本质区别：

| 维度 | 方案 A：SharpLink 二进制帧 + JSON 载荷 | 方案 B：边界 JSON-RPC 2.0 适配层（本 RFC 推荐） |
|---|---|---|
| 外部语言接入成本 | 仍需在目标语言实现 SharpLink 帧头、握手、流控、心跳、取消状态机 | **极低**：直接用各语言现成 HTTP / WebSocket / JSON-RPC 库（<30 行代码） |
| 浏览器 / curl / 现成调试工具 | 无法直接访问 | **原生直接可用**（curl / 浏览器 WebSocket / Postman / CLI） |
| 双向 Peer RPC 契合度 | 需在每门语言重做完整双向帧状态机 | **天然契合**：JSON-RPC 2.0 over WebSocket/stdio 本身即双向对等模型（同 LSP/MCP） |
| 对 C# 原生二进制热路径的影响 | 需在核心传输层维持额外分支 | **绝对 0 影响**：独立旁路监听器，原生二进制会话完全不感知 |

---

## 3. JSON-RPC 2.0 边界适配架构（`SharpLink.Interop.JsonRpc`）

### 3.1 总体数据流（复用 RFC-003 Schema + NativeAOT 友好）

```text
Python / TS / Go / Browser
   │  JSON-RPC 2.0 (HTTP POST / WebSocket / stdio)
   ▼
SharpLink.Interop.JsonRpc (独立可选包)
   ├─ 1. 认证凭据提取 ──► 复用 ISharpLinkServerAuthenticator
   ├─ 2. 准入与限流   ──► 复用 SharpLink.Server AdmissionController
   ├─ 3. Schema 路由  ──► 消费 RFC-003 纯数据 Schema (或 STJ 源生成绑定)
   ├─ 4. 编解码桥接   ──► Utf8JsonReader/Writer ↔ SharpPack / 目标服务派发 (0 反射, NativeAOT)
   └─ 5. 错误/取消映射 ──► SharpLinkErrorCode ↔ JSON-RPC error object
   ▼
既有 C# SharpLink 服务实现（零代码改动）
```

### 3.2 支持的三种传输承载
1. **HTTP POST（`/rpc`）**：适合无状态 Unary 请求与简单批处理（JSON-RPC Batch，受 `MaxBatchSize` 限制）。
2. **WebSocket（`/rpc/ws`）**：完整支持 **Unary、OneWay Notification、服务端流式推送、客户端取消、以及 RFC-002 Peer RPC 双向互调**（服务端可主动向已连入的异构客户端发送 JSON-RPC Request 并等待回复）。
3. **stdio（标准输入/输出，Content-Length 或 NDJSON 分帧）**：适合本地子进程插件桥接、CLI 与 IDE/工具链集成。

### 3.3 协议语义映射规范

| SharpLink 语义 | JSON-RPC 2.0 映射 | 说明 |
|---|---|---|
| **Unary 调用** | `{"jsonrpc":"2.0","id":1,"method":"Pricing.Calculate","params":{...}}` | 同时支持按名对象参数（`params: {...}`，查 Schema 字段名）和按位数组参数（`params: [...]`） |
| **OneWay 调用** | JSON-RPC Notification（**省略 `id` 字段**） | 无回复语义与 SharpLink OneWay 一一对应 |
| **方法自发现** | 内置系统方法 `sharplink.schema.list` / `sharplink.schema.get` | 需服务端显式开启自省且通过认证授权（对齐 RFC-003） |
| **超时与元数据** | HTTP Header（如 `X-SharpLink-Timeout-Ms`、`X-SharpLink-Meta-*`）或 WebSocket 扩展信封 `_meta` | 仅白名单前缀映射为 `SharpLinkMetadata`，受 `MaxMetadataBytes` 约束 |
| **取消（WebSocket/stdio）** | `{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":1}}` | 沿用 LSP/JSON-RPC 业界约定，触发服务端 `CancellationToken` 取消 |
| **流式输出（ServerStreaming，WebSocket）** | 首请求返回 `{"streamId":"s1"}` → 服务端持续推送通知 `{"method":"$/stream/item","params":{"streamId":"s1","seq":0,"data":...}}` → 结束推 `$/stream/complete`（含可选错误）；客户端发 `$/stream/cancel` 中止 | 客户端按需发 `$/stream/credit` 控速（默认有界信用窗口，防止慢消费撑爆服务端内存） |
| **双向 Peer 回调（WebSocket/stdio）** | 服务端发带 `id`（字符串前缀区分域，如 `"s:1"`）的 JSON-RPC Request，异构客户端回 `result`/`error` | 与 RFC-002 奇偶分域思想一致，彻底避免双向 `id` 碰撞 |

### 3.4 结构化错误码映射（`SharpLinkErrorCode` ↔ JSON-RPC `error`）

JSON-RPC 2.0 保留 `-32000..-32099` 为实现自定义服务端错误区间，并在 `error.data` 中保留完整 SharpLink 结构化错误码（调用方永远按 `data.code` / `data.detailCode` 分支，不解析 `message`）：

| `SharpLinkErrorCode` | JSON-RPC `code` | `data.code` | 说明 |
|---|---:|---|---|
| 解析/协议格式错误 | `-32700` / `-32600` | `ProtocolViolation` | 标准 JSON-RPC Parse/Invalid Request |
| `Unimplemented` / 未知方法 | `-32601` | `Unimplemented` | Method not found |
| `InvalidArgument` | `-32602` | `InvalidArgument` | Invalid params |
| `Internal` / 未映射异常 | `-32603` | `Internal` | 默认安全脱敏消息，遵守 `EnableDetailedErrors` |
| `Cancelled` | `-32001` | `Cancelled` | 请求取消 |
| `DeadlineExceeded` | `-32002` | `DeadlineExceeded` | 超时 |
| `Unavailable` | `-32003` | `Unavailable` | 服务不可用/排空中 |
| `ResourceExhausted` | `-32004` | `ResourceExhausted` | 限流/超限（附 `data.detailCode`） |
| `AuthenticationRejected` / `AuthenticationExpired` | `-32005` / `-32006` | 同左 | 认证拒绝或凭据过期 |
| `AuthorizationDenied` / `PermissionDenied` | `-32007` | 同左 | 权限不足 |

---

## 4. 安全与资源边界

1. **统一认证与授权**：HTTP/WebSocket 入口复用 `ISharpLinkServerAuthenticator`（显式配置凭据提取器，不自动把未校验 Header 当身份）；非 loopback 监听同样遵守强制 TLS 与显式认证门禁，并内置 WebSocket `Origin` 校验防 CSWSH。
2. **统一背压与限流**：所有经 JSON-RPC 进入的调用均经过服务端既有 `AdmissionController` 并发与速率限制，受 `MaxJsonPayloadBytes`（默认 1 MiB）、`MaxJsonDepth`（默认 32）、`MaxBatchSize`（默认 32）和单 WebSocket 最大活跃流数限制。
3. **NativeAOT 零反射**：编解码全部基于 `Utf8JsonReader` / `Utf8JsonWriter` + RFC-003 静态 Schema（或可选 `System.Text.Json` 源生成上下文），保证 `PublishAot=true` 零 Trim/AOT 警告。
4. **对原生二进制零干扰**：未安装/未启用 `SharpLink.Interop.JsonRpc` 时，核心包无任何依赖增量；即便同进程开启旁路监听，原生二进制会话热路径 0 额外分支与 0 分配增量。

---

## 5. Tier 2 长期预留：面向未来原生多语言二进制 SDK

为避免 4.0 过早陷入多语言维护泥潭、同时不给未来埋坑，4.0 同步冻结两项轻资产：
1. **Portable Wire Profile 正式规范文档**：精确定义 Protocol v3 帧头、握手、流控与 Portable 类型编码字节布局（明确排除 `.NET-only` `UnsafeBlit`）。
2. **黄金测试向量集（Golden Wire Vectors）**：由 C# 端导出标准二进制帧与 Schema 样本，未来任何第三方或官方 Rust / Go / TypeScript SDK 只需通过同一套黄金向量测试即可证明线协议兼容。

---

## 6. 验收标准（对应 Exp 4）

1. 零改动 C# 服务端挂载 JSON-RPC 桥接包后，真实 **Python 3** 与 **Node.js/TypeScript** 客户端均可在 `<30` 行代码内跑通：HTTP Unary、WebSocket Unary/Notification/ServerStreaming、`$cancelRequest` 取消、以及 **WebSocket 双向 Peer 回调**。
2. 全套 `SharpLinkErrorCode`、认证拒绝、Admission 限流拒绝映射准确无误。
3. 开启 JSON-RPC 旁路对同一服务端上原生 SharpLink 二进制客户端的吞吐、P99 和 0GC 分配影响为 **0**。
4. `PublishAot=true` 零 Trim/AOT 警告编译通过并正常运行。
