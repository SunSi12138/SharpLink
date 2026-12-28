# SharpLink 4.0 四项独立预研实验总汇（审阅入口）

- **汇总日期**：2026-12-28
- **测试环境**：`SunSiDesktop`（Windows x64, 32 核, .NET `10.0.15` Release JIT, Python `3.12.10`, Node.js `v24.24.0`）
- **计划总纲**：[00-experiments-plan.md](../00-experiments-plan.md)

## 总览表

| 实验 | 对应 RFC | 结论 | 核心实测数据 | 关键架构发现 / 约束 | 详细报告 |
|---|---|---|---|---|---|
| **Exp 1** | [RFC-001（Protocol v3 + 自动绑定）](../RFC-001-protocol-v3-and-auto-binding.md) | **GO** | 40ms RTT 冷启动 **`-33.8%`**（`-63.45 ms`，省 1 RTT）；热路径自动绑定 **`0.000 B/RPC`**（`c=1`）；`c=1`/`c=32` QPS **`+2.37%` / `+1.00%`**；16 并发合流 1 次 `Bind` + 8B `routeId` ABA 拦截全过 | 8B `uint64 routeId`（`[40b gen \| 24b slot]`）兼得 24B 8字节对齐、O(1) 数组直查与永不回绕 ABA 防护；正式实现需用分块/倍增路由表控内存 | [exp1-report.md](./exp1-report.md) |
| **Exp 2** | [RFC-002（Peer RPC）](../RFC-002-peer-rpc.md) | **GO** | 10 节点 500/500 定向反向调用 0 串流；双向同时 `GoAway` 16/16 排空；重入混沌压测 Naive **复现死锁** vs RFC-002 **10/10 轮零死锁**（心跳 max `19.62 ms`）；单向零税（`0.010 B/RPC`, QPS `+1.47%~+4.38%`） | **实证捕获核心不变量**：`StreamComplete` 必须与同流 `StreamData` 共享同一优先级 FIFO 车道（严禁跨车道超车）；仅跨请求 `Unary Response` 与 `Control` 允许超车 `BulkStream` | [exp2-report.md](./exp2-report.md) |
| **Exp 3** | [RFC-003（动态能力 2.0 + Schema 自省）](../RFC-003-dynamic-capabilities-v2-and-schema-introspection.md) | **GO** | 恶意 Schema 4/4 fail-closed；双代灰度 `c=8` 175 万次实时调用 **0 错误**、0ms 回滚（`300 ns`）、R1 ALC **100% 卸载**；Mode 2b 流式 JSON↔SharpPack 达 **88.1 万~242 万 ops/s** 且仅 **`136 B/op`**；Mode 3 本地 IL Emit 冷启动仅 **`2.94 ms`** 且 100% 可卸载 | **三态分工清晰落地**：Mode 1（源码生成）与 Mode 2b（AOT 友好流式转码）优先进入官方扩展包；Mode 3（JIT 白名单本地 IL Emit 进可卸载 ALC）性价比高于预期，可作为独立可选 JIT 扩展包保留 | [exp3-report.md](./exp3-report.md) |
| **Exp 4** | [RFC-004（跨语言 JSON-RPC 2.0 适配）](../RFC-004-cross-language-and-jsonrpc-interop.md) | **GO** | `IsAotCompatible` + AOT/Trim 分析器 **0 警告**；Python 3（HTTP + stdio）与 Node.js 24（WS + 流式 + 双向 Peer 回调 + `$/cancelRequest`）全部零第三方依赖一次通过；WS JSON-RPC 吞吐达原生二进制 ~49%（P50 仅 `+72.7 us`） | 边界 JSON-RPC 2.0（HTTP / WS / stdio）对 C# 原生二进制路径零侵入，WebSocket/stdio 原生对齐 Peer RPC 双向模型，推荐以独立扩展包 `SharpLink.Interop.JsonRpc` 交付 | [exp4-report.md](./exp4-report.md) |

## 推荐的 4.0 实施先后顺序（基于实测证据）
1. **第零批（4.0 架构底座与破兼容清理）**：[RFC-005（4.0 破坏性清理与核心重构清单）](../RFC-005-v4-breaking-cleanup-and-architecture-refactor.md) —— Builder 命名统一、收拢强类型拦截器、公开 API 瘦身 + Generated ABI v6、`PendingRequestTable` 下沉与可缩容分页（`#1103`）、流分发器单对象两阶段统一、`ITransportConnection` 可选能力接口、`baseline.json` 巨石拆解。
2. **第一批（4.0 Core 线协议）**：`RFC-001`（Protocol v3 + 8B `routeId` + 握手捎带/自动绑定去强制手动 `Prepare`）+ `RFC-003 Part A`（同连接双代并存灰度 + 新增方法兼容）。
3. **第二批（4.0 Flagship）**：`RFC-002`（Peer RPC 对称会话 + 奇偶 RequestId + 优先级防死锁与同流 FIFO 约束）。
4. **第三批（4.0 / 4.1 官方扩展包）**：`RFC-003 Part B`（`SharpLink.Schema` + Mode 1 CLI + Mode 2 泛化适配 + 可选 Mode 3 JIT Emit）与 `RFC-004`（`SharpLink.Interop.JsonRpc`）。
