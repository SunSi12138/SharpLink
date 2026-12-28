# Exp 3 实验报告：纯数据契约 Schema 自省（三态消费横向实测）+ 同连接双代灰度与 ALC 卸载

- **实验时间**：2026-12-28
- **运行环境**：`SunSiDesktop`（Windows 10.0.26200 x64，32 核，.NET `10.0.15` Release JIT）
- **原型源码**：`Exp3.SchemaModesBench/Program.cs`
- **关联 RFC**：[RFC-003-dynamic-capabilities-v2-and-schema-introspection.md](../RFC-003-dynamic-capabilities-v2-and-schema-introspection.md)
- **结论**：**GO（双代灰度与 Mode 1/2/3 全部通过验证，且发现 Mode 2b 零节点流式 JSON↔SharpPack 极具网关价值）**

---

## 1. 恶意 Schema 安全对抗用例（4/4 Fail-Closed）

| 用例 | 恶意输入 | 结果 |
|---|---|---|
| **S1** | 超大 Schema（`300 KiB > 256 KiB` 上限） | **PASS（拒绝）** |
| **S2** | 循环类型引用（`A -> B -> A`） | **PASS（DFS 检测环拒绝）** |
| **S3** | 超深嵌套（`40 层 > 32 层` 上限） | **PASS（拒绝）** |
| **S4** | 未知字段类型码（`kind=250`） | **PASS（拒绝）** |

全程只处理纯数据字节，**0 字节对端 IL 执行，0 崩溃**。

---

## 2. 三态消费模式横向基准（全量 Encode + Decode 往返）

- **冷启动耗时**：Mode 1 生成 3 个 DTO 的 C# 源码 = **`0.302 ms`**；Mode 3 白名单本地 IL Emit 到可卸载 ALC（3 个 DTO）= **`2.94 ms`**。
- **线格式一致性**：Baseline / Mode 1、Mode 2a、Mode 2b、Mode 3 对 `TinyDto`、`OrderDto`、`BulkDto` 产出的二进制字节流 **100% 逐字节相等**。

### 2.1 `TinyDto`（`int, int, long`，16 B 线宽，500,000 次往返）

| 模式 | NativeAOT | 延迟（ns/op） | 吞吐（ops/s） | GC 分配（B/op） |
|---|---|---:|---:|---:|
| **Baseline / Mode 1（静态编译 Struct）** | 支持 | `62.3 ns` | `16,062,709` | **`0.0 B`** |
| **Mode 3（JIT 白名单 IL Emit 进 ALC）** | 仅 JIT | **`17.1 ns`** | **`58,574,759`** | `32.0 B`（类壳；若用 struct 可 0 B） |
| **Mode 2a（无编译动态 `object?[]`）** | 支持 | `110.6 ns` | `9,037,767` | `120.0 B` |
| **Mode 2b（无编译流式 JSON↔SharpPack）** | 支持 | `413.1 ns` | `2,420,737` | `136.0 B` |

### 2.2 `OrderDto`（`long, string, double, string[10]` 嵌套集合，200,000 次往返）

| 模式 | NativeAOT | 延迟（ns/op） | 吞吐（ops/s） | GC 分配（B/op） |
|---|---|---:|---:|---:|
| **Baseline / Mode 1（静态编译）** | 支持 | `713.3 ns` | `1,401,957` | `616.0 B` |
| **Mode 3（JIT 白名单 IL Emit 进 ALC）** | 仅 JIT | **`252.7 ns`** | **`3,956,627`** | **`616.0 B`**（与手写编译版逐字节相等） |
| **Mode 2a（无编译动态 `object?[]`）** | 支持 | `779.2 ns` | `1,283,404` | `672.0 B`（仅 `+56 B`） |
| **Mode 2b（无编译流式 JSON↔SharpPack）** | 支持 | `1,135.1 ns` | **`880,975`** | **`136.0 B`**（**比 C# DTO 反序列化还少 480 B！**） |

### 2.3 `BulkDto`（`long, string, byte[4096]`，50,000 次往返）

| 模式 | NativeAOT | 延迟（ns/op） | 吞吐（ops/s） | GC 分配（B/op） |
|---|---|---:|---:|---:|
| **Baseline / Mode 1（静态编译）** | 支持 | `431.7 ns` | `2,316,166` | `4,224.0 B` |
| **Mode 3（JIT 白名单 IL Emit 进 ALC）** | 仅 JIT | **`330.6 ns`** | **`3,024,730`** | **`4,224.0 B`** |
| **Mode 2a（无编译动态 `object?[]`）** | 支持 | `489.8 ns` | `2,041,466` | `4,256.0 B` |
| **Mode 2b（含 4 KiB Base64 编解码）** | 支持 | `824.1 ns` | **`1,213,510`** | `4,256.0 B` |

> **关键发现（超出预期）**：
> 1. **Mode 2b（零 `JsonNode` 流式 JSON↔SharpPack 直转）** 在网关/跨语言场景表现极其惊艳：对 10 元素嵌套 `OrderDto` 达到 **88.1 万次/秒** 且仅分配 **`136 B/op`**（因为跳过 C# 中间字符串数组构造，GC 甚至低于反序列化为 C# 对象！），且 **100% 兼容 NativeAOT**。
> 2. **Mode 3（白名单本地 IL Emit 到可卸载 ALC）** 3 个 DTO 冷启动仅 **`2.94 ms`**，稳态性能与分配完全追平手写静态代码（`616 B` / `4,224 B`），且回收验证通过（`WeakReference.IsAlive == false`）。

---

## 3. Mode 3 可卸载 ALC 与同连接双代灰度实测

- **Mode 3 可卸载动态程序集回收**：**PASS**（GC 触发后 `WeakReference` 100% 回收，零强引用泄漏）。
- **同连接双代并存灰度（`c=8` 并发实时打压）**：
  - 实时切换链路：`100% R1 → 90/10 灰度 → 50/50 → 0ms 瞬时回滚（原子写耗时 300 ns）→ 100% R2 → R1 Draining 排空释放`；
  - 总计执行 **`1,138,074` 次 R1 + `615,427` 次 R2 = `175.3 万` 次并发调用**，全程 **0 错误**；
  - R2 新增方法 `CalculateBatch` 在不打扰 R1 调用方的前提下验证通过；
  - R1 释放并排空后，其可卸载动态程序集 `WeakReference` 确认 **100% 被 GC 卸载回收**。

---

## 4. 审阅结论与三态分工拍板

- **决策：GO**。
  - **Part A（同连接双代灰度 + 0ms 回滚 + 新增方法兼容）**：直接纳入 **4.0 核心**。
  - **Part B 三态定位**：
    - **Mode 1（CLI 源码生成）** 与 **Mode 2b（流式 JSON↔SharpPack 直转，NativeAOT 友好）** 性价比最高，优先作为官方扩展包落地；
    - **Mode 3（JIT 白名单本地 IL Emit 进可卸载 ALC）** 实测冷启动仅 `2.94 ms`、性能追平静态编译且 100% 可卸载，值得作为**独立可选 JIT 扩展包**（`SharpLink.DynamicClient.Emit`）保留给高频动态插件宿主场景！
