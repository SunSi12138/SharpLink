# RFC-003：原生动态能力 2.0（同连接双代灰度 + 纯数据契约 Schema 自省与三态适配）

- **状态**：Verified — **GO**（已通过 [Exp 3 实测报告](./results/exp3-report.md)，2026-12-28）
- **目标版本**：SharpLink 4.0（自省消费扩展包按实测结果决定随 4.0 或 4.1 发布）
- **关联实验**：[Exp 3](./00-experiments-plan.md#4-实验三exp-3纯数据-schema-自省与三态消费模式横向实测)
- **依赖 RFC**：[RFC-001（Protocol v3 8B `routeId`）](./RFC-001-protocol-v3-and-auto-binding.md)、[RFC-002（Peer RPC）](./RFC-002-peer-rpc.md)

---

## 1. 背景与问题陈述

SharpLink 3.x 已经具备少见的底层原生动态能力：基于可卸载 `AssemblyLoadContext` 的动态程序集加载/替换、引用彻底归零（支持 ALC 卸载回收）以及多集群运行时增删改。但在真实生产热更新与生态自发现场景中，3.x 仍存在四处明显卡点：

1. **换代只能“冻结 → 一刀切”**：3.x 的 `ReplaceAssemblyCoordinatedAsync` 要求先冻结 R1 路由再全量切到 R2，换代窗口存在短暂不可用，且无法做 **5%→50%→100% 灰度放量** 或 **0ms 瞬时回滚**。
2. **双端强同步编排繁琐**：服务端替换时客户端必须同时显式调用 `JoinVersionChangeAsync`。
3. **契约演进被整组程序集哈希锁死**：只要新版本给接口新增了一个方法，哈希变化就无法复用原连接平滑升级。
4. **远端契约对外部工具/动态消费方是黑盒**：现有 `VersionInventory` 仅返回不透明的 `ContractId` / `AssemblyHash`，无法支持 CLI 自发现、泛化网关自动适配或零手工共享 Contract 的消费模式。

本 RFC 将“动态能力 2.0”拆分为两个高内聚模块：
- **Part A**：同连接双代并存灰度、方法级兼容演进与推送式换代编排；
- **Part B**：纯数据契约 Schema 自省（严格禁止网络传 DLL）与三态消费适配体系。

---

## 2. Part A：同连接双代并存灰度与方法级平滑演进

### 2.1 非冻结双代路由（借力 Protocol v3 8B 分代 `routeId`）
在 Protocol v3 中，每条路由是会话局部的 `uint64 routeId`（`[40b generation | 24b slotIndex]`，见 RFC-001）：

```text
Session InboundRoutes[]:
  slot = 10, gen = 1  (routeId = 0x0000000001_00000A) ──► (IPricing.Calculate, Gen = R1, Active)
  slot = 11, gen = 2  (routeId = 0x0000000002_00000B) ──► (IPricing.Calculate, Gen = R2, Active)
  slot = 12, gen = 2  (routeId = 0x0000000002_00000C) ──► (IPricing.CalculateBatch, Gen = R2, Active)
```

- **加载 R2 不冻结 R1**：服务端将 R2 装入新代次后，向活跃连接分配新的 `routeId` 区间，R1 原有 `routeId` 维持完全可调用状态。
- **零中断窗口 + 槽位安全复用防 ABA**：同一物理连接上，发往 `slot=10 (gen=1)` 的请求进 R1，发往 `slot=11 (gen=2)` 的请求进 R2，互不干扰；将来 R1 退场释放 `slot=10` 后，即便 R3 复用 `slot=10`（分配 `gen=3`），迟到的旧 R1 帧也会因 `gen=1 != 3` 被协议层瞬间拦截。

### 2.2 本地切流、灰度与 0ms 回滚
- **策略接口**：允许在服务端或客户端挂载轻量无分配路由选择器 `ISharpLinkGenerationRouter`：
  - 按百分比权重（如 `95% R1 / 5% R2`）；
  - 按请求 Metadata（如 `canary=true`、`tenant=internal` 走 R2）；
  - 按本地错误率/延迟观测自动降级。
- **0ms 回滚**：观测到 R2 异常时，本地以单条 64 位原子写切回 R1 `routeId`，下一微秒所有新请求立即回到 R1，**零网络往返、零重连**。
- **安全退场与 ALC 卸载**：当 R2 稳定承接 100% 流量后，显式将 R1 标记为 `Draining` → 停止新请求分配 → 等待 R1 在途调用与流归零 → 发送 `Release(routeId)` 并清理全部框架强引用，确保 R1 的 `AssemblyLoadContext` 可被 GC 彻底回收。

### 2.3 方法级兼容演进与明确边界
- **支持**：方法签名哈希替代“整程序集哈希锁死”。R2 保留 `CalculateAsync` 签名不变并新增 `CalculateBatchAsync` 时，老客户端继续使用旧 `routeId` 调老方法，新客户端可同时绑定新旧方法。
- **明确非目标（保护性能底盘）**：**不引入** Protobuf 风格的 DTO 字段 Tag 编码来实现单个 DTO 结构体内部的任意增删字段兼容。SharpPack 连续 span 读写与 0GC 依赖位置编码；DTO 演进继续坚持显式新契约类型（如 `PricingRequestV2`）或自定义 Codec。

### 2.4 推送式换代通知（消除双端强同步起舞）
- 依托 RFC-001 控制通道与 RFC-002 Peer 能力，服务端加载 R2 或标记 R1 `Draining` 时，主动发送 `RouteCatalogChanged` 控制通知（仅携带声明信息，遵守“**Peer can inform me, but peer cannot mutate me**”铁律）；
- 客户端收到通知后由本地策略决定是否静默后台绑定 R2 新 `routeId` 并按本地策略切流，不再强制业务手动同步协调 `JoinVersionChangeAsync`。

---

## 3. Part B：纯数据契约 Schema 自省与三态消费适配

### 3.1 安全红线：绝不通过网络传输或加载对端 `.dll`
通过 RPC 传输 `.dll` 并加载本质上等价于 **RCE（远程代码执行）**（模块初始化器、静态构造、恶意 IL），且与 **NativeAOT 根本不兼容**。

因此，SharpLink 4.0 自省机制**只暴露纯数据、不可执行的契约描述（`SharpLinkContractSchema`）**。

### 3.2 编译期生成的静态纯数据 Schema
- **Opt-in 显式开启**：通过契约特性 `[SharpLinkDiscoverable]` 或 MSBuild 选项触发 Source Generator 在**编译期**把契约元数据编译为静态只读字节块（`ReadOnlySpan<byte>`），**运行期零反射、100% 支持 NativeAOT**。
- **不开启零成本**：未标记可发现的契约不生成任何 Schema 字节，不增大包体积，热路径零开销。
- **Schema IR 内容（语言无关）**：
  - 契约逻辑名、命名空间、版本标签、`ContractId`；
  - 方法列表：方法名、调用形态（Unary / OneWay / ClientStream / ServerStream / Duplex / NamedStream）、幂等标注、流参数名、请求与响应类型引用、方法签名哈希；
  - 类型定义表（DAG，禁止无限递归）：
    - 标注 `Portable`（整数/浮点/bool/UTF-8 string/bytes/array/map/struct/enum/nullable/timestamp/uuid）或 `.NET-Extension`；
    - 结构体字段的顺序位置索引、字段名、类型引用、可空性与编码规则。
- **默认关闭与安全约束**：
  - 服务端必须显式调用 `.EnableSchemaIntrospection(...)` 并受认证/授权控制（可按契约白名单暴露）；
  - 消费端解析 Schema 强制施加硬上限：`MaxSchemaBytes`（默认 256 KiB）、`MaxTypes`（默认 512）、`MaxNestingDepth`（默认 32）、严格检测循环引用与未知类型码，任何违规立刻 fail-closed。

### 3.3 同一份 Schema 的三种消费与适配模式

消费方根据自身对**性能、NativeAOT、实时动态性**的权衡，自由选用三种模式（均位于核心包之外的独立扩展包）：

| 模式 | 形态与工作流 | 适用场景 | NativeAOT | 安全模型 | 预期性能 |
|---|---|---|---|---|---|
| **Mode 1：开发/CI 期源码生成** | `sharplink pull` 拉取纯数据 Schema → 生成可读 C# 接口与 DTO 源码 → 走现有 Source Generator 编译成常规 Contract DLL | 微服务间常规开发、替代手工维护共享 Contract NuGet 包、跨语言 SDK 生成 | **100% 支持** | 最高（纯源码可 `git diff` 审阅） | **与手写强类型完全一致（0GC）** |
| **Mode 2：运行期无编译泛化适配** | 独立包 `SharpLink.DynamicClient` 直接按 Schema 解释读写 SharpPack 二进制流（映射到 `JsonNode` / `DynamicRecord`） | API 网关、CLI 调试器（类 `grpcurl`）、管理后台、压测平台、JSON-RPC 桥接（RFC-004） | **100% 支持** | 高（零代码生成、纯数据解释） | 中等（有动态对象/盒装开销，待 Exp 3 实测） |
| **Mode 3：JIT 受限本地内存生成** | 独立包 `SharpLink.DynamicClient.Emit` 校验纯白名单 Schema → 由**本地可信生成器**产出纯数据 DTO + `IRpcCodec` → 装入可卸载 `AssemblyLoadContext` | 纯 JIT 宿主/插件平台：运行期发现新服务后需长期高频调用，需规避 Mode 2 解释开销 | 仅 JIT | 中高（绝不执行对端 IL，仅由本地受限白名单生成器出码） | 接近强类型（待 Exp 3 实测对比 Mode 2 性价比） |

### 3.4 动态适配（Adaptation）语义
- 在 Mode 2（泛化调用）与 Mode 1（生成适配层）中，消费方可根据 Schema 中的字段名与顺序元数据实现：
  - **零代码网关自动挂载**：后端热加载新服务后，网关收到 `RouteCatalogChanged` → 拉取新 Schema → 自动映射对外接口；
  - **显式字段名映射**：外部 JSON/字典按字段名传入，适配器按 Schema 规定的紧凑位置顺序编码进 SharpPack 字节流，调用方无需关心底层位置布局。

---

## 4. 包边界隔离

- `SharpLink.Abstractions` / `SharpLink.Client` / `SharpLink.Server` / `SharpLink.Runtime`：仅包含 Part A 所需的 8B `routeId` 双代管理与可选只读 Schema 字节暴露接口，**零动态解析依赖**。
- `SharpLink.Schema`：纯数据 Schema IR 编解码、严格安全校验器（NativeAOT 友好）。
- `SharpLink.DynamicClient`：Mode 2 无编译泛化调用器（NativeAOT 友好）。
- `SharpLink.DynamicClient.Emit`（视 Exp 3 实测结论决定是否立项）：Mode 3 JIT 本地受限生成扩展。
- `SharpLink.Cli`（`dotnet tool`）：Mode 1 `sharplink pull` 源码生成 + 交互式自省调试命令。

---

## 5. 验收标准（对应 Exp 3）

1. 双代并存灰度：长连接并发 `c=8` 下完成 `R1 → 90/10 → 50/50 → 0ms 回滚 → 100% R2 → R1 释放`，全程 **0 失败**，且 R1 的 `AssemblyLoadContext` 100% 回收。
2. Mode 1 性能与 GC 分配与手写强类型完全持平；Mode 2 在 `PublishAot=true` 下零警告运行并完成端到端调用。
3. 产出 Mode 1 / Mode 2 / Mode 3 在 3 类代表 DTO 上的吞吐、P99、GC 分配、冷启动耗时与内存常驻对照表，据此拍板 Mode 3 的去留。
4. 畸形/超深/超大/未授权 Schema 对抗用例 100% fail-closed。
