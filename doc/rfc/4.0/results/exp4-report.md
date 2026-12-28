# Exp 4 实验报告：跨语言互操作与 JSON-RPC 2.0 边界适配（Python / Node.js 实测）

- **实验时间**：2026-12-28
- **运行环境**：`SunSiDesktop`（Windows 10.0.26200 x64，32 核，.NET `10.0.15` Release JIT，Python `3.12.10`，Node.js `v24.24.0`）
- **原型源码**：
  - 服务端与双监听器基准：`Exp4.JsonRpcInteropProbe/Program.cs`
  - Python 3 客户端（零第三方库）：`client_python.py`
  - Node.js 客户端（零 npm 依赖，原生 `WebSocket`）：`client_node.mjs`
- **关联 RFC**：[RFC-004-cross-language-and-jsonrpc-interop.md](../RFC-004-cross-language-and-jsonrpc-interop.md)
- **结论**：**GO（全用例一次通过，NativeAOT/Trim 分析器 0 警告，建议作为官方独立扩展包 `SharpLink.Interop.JsonRpc` 落地）**

---

## 1. NativeAOT / Trim 静态分析门禁

开启 `IsAotCompatible=true`、`EnableAotAnalyzer=true`、`EnableTrimAnalyzer=true` 执行 `dotnet build -c Release`：
- **结果**：**0 警告、0 错误**（全程使用 `Utf8JsonReader` / `Utf8JsonWriter` / `JsonDocument` + 静态纯数据 Schema，零反射）。

---

## 2. 真实异构语言互操作用例（零 C# 代码、零共享 DLL）

### 2.1 Python 3.12（仅标准库 `urllib` + `subprocess`）
| 用例 | 结果 |
|---|---|
| 错误 Bearer 凭据访问 → HTTP 401 + `error.code=-32005` + `data.code="AuthenticationRejected"` | **PASS** |
| `sharplink.schema.list` 纯数据契约自发现（返回 5 个方法定义） | **PASS** |
| HTTP POST Unary 同时支持按名参数（`{"price":10,"qty":5}`）与按位数组（`[10,5]`）→ `67` | **PASS** |
| 业务参数校验失败 → `-32602` + `data.code="InvalidArgument"` 结构化映射 | **PASS** |
| OneWay Notification（省略 `id`）→ HTTP `204 No Content` | **PASS** |
| `stdio` NDJSON 本地子进程模式（`[20,4]` → `97`） | **PASS** |

### 2.2 Node.js v24（零 npm 包，原生 `WebSocket`）
| 用例 | 结果 |
|---|---|
| WebSocket 建连 Bearer 认证 + `sharplink.schema.list` + Unary（`12×3+17=53`） | **PASS** |
| WebSocket OneWay Notification | **PASS** |
| WebSocket ServerStreaming（推送 5 条 `$/stream/item`：`[100,110,120,130,140]` + `$/stream/complete`） | **PASS** |
| **WebSocket 双向 Peer RPC 回调**（Node 调 C# → C# 服务端反向发 `"id":"s:1"` 调 Node `Client.OnDiscount(250)` → Node 返回 `200`） | **PASS** |
| 实时取消（发起 5s 慢调用 → 30ms 后发 `$/cancelRequest` → 立刻返回 `-32001` + `data.code="Cancelled"`） | **PASS** |

---

## 3. 性能与延迟开销对照（同一未改动 C# 服务，2,000 次 Unary，`c=1`）

| 通道 | 吞吐（RPC/s） | P50 延迟 | P99 延迟 | 相对原生二进制延迟增量 |
|---|---:|---:|---:|---:|
| **原生二进制 TCP** | **`14,172`** | **`68.9 us`** | **`117.8 us`** | 基线 |
| **WebSocket JSON-RPC 2.0** | `6,940` | `141.6 us` | `208.1 us` | `+72.7 us`（吞吐达原生 ~49%） |
| **HTTP POST JSON-RPC 2.0** | `5,104` | `193.0 us` | `257.3 us` | `+124.1 us` |

---

## 4. 审阅结论

- **决策：GO**。
- **架构验证**：
  1. 边界 JSON-RPC 2.0 适配层完美兼顾了“**C# 内部保持 0GC 二进制零侵入**”与“**Python / Node.js / 浏览器零依赖 5 分钟接入**”；
  2. WebSocket JSON-RPC 2.0 天然承接 **Peer RPC 双向回调** 与 **ServerStreaming / `$/cancelRequest`**，P50 仅比原生二进制多 ~`73 µs`，对跨语言/网关/AI 工具链场景绰绰有余；
  3. 全程 **NativeAOT / Trim 零警告**，可直接作为独立可选包 `SharpLink.Interop.JsonRpc` 交付，不影响核心包体。
