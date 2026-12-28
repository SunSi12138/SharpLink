# RFC-005：SharpLink 4.0 破坏性 API 清理与核心架构重构清单

- **状态**：Draft（与 RFC-001 ~ RFC-004 组成 SharpLink 4.0 完整破坏性升级蓝图）
- **目标版本**：SharpLink 4.0
- **关联审计**：[Issue #1103（3.x 常驻内存与固定容量审计）](https://github.com/SunSi12138/SharpLink/issues/1103)、`eng/maintainability/baseline.json`（Issue `#350` 历史巨石文件债）、`eng/public-api/3.3.0/`

---

## 1. 动机与定位

SharpLink 从 2.0 演进到 3.3 期间，为了守住 3.x API/ABI 兼容性并把热路径分配打到 `0.00 B/RPC`，在代码库中积累了若干只能在 **4.0 破兼容大版本** 一次性根治的结构性债务：
- `SharpLink.Abstractions` 公开 API 面膨胀至 1,722 行（远超 Client/Server/Runtime 之和）；
- 新旧两代拦截器（6 套注册入口）平行维护，内部状态机与池代码高度冗余；
- 流式子系统拆在 4 个千行巨石文件中（近 5,000 行），跨对象租约交接是近期最集中的并发竞态源头；
- `eng/maintainability/baseline.json` 仍保留 13 个 >800 行的历史豁免文件。

本 RFC 明确列出 4.0 窗口同步执行的 **6 项破坏性清理与架构重构**，保证 4.0 不仅功能跃升，而且代码更精简、公开面更干净、高连接常驻内存更低。

---

## 2. 公开 API 破坏性清理（Breaking Surface Cleanup）

### 2.1 Builder 与类型命名统一
- `SharpClientBuilder` → **`SharpLinkClientBuilder`**（与 `SharpLinkServerBuilder`、`SharpLinkMultiClusterClientBuilder` 对齐）。
- 明确 Peer 双向渐进解锁能力（详见 RFC-002）：`SharpLinkClientBuilder` 可直接 `.AddService<T>()`，监听端通过 `IPeerSession.GetProxy<T>()` 反向调用，且同进程宿主可共享单一 `SharpLinkRuntimeContext`。

### 2.2 拦截器体系大收拢（删旧留强）
- **移除** 历史装箱弱类型拦截器接口（`ISharpLinkClientInterceptor`、`ISharpLinkServerInterceptor`、`ISharpLinkUnaryInterceptor`、`ISharpLinkRequestInterceptor`、`ISharpLinkResponseInterceptor`）。
- **统一收敛** 为单一强类型 0GC 拦截管道（`ISharpLinkInterceptor` + 编译期/源生成派发，双向 Peer 复用同一套接口）。
- **收益**：直接消除 `SharpLinkClient.Interceptors.cs`（765 行）与 `SharpLinkServer.Interceptors.cs`（784 行）中的平行双轨分支和旧对象包装器。

### 2.3 公开 API 表面大减肥 & Generated ABI v6 隔离
- 将线协议编解码实现细节（原 `ProtocolV2FrameParser`、`ProtocolV2PayloadCodec` 等）从 `SharpLink.Runtime` 公开面降为 `internal`，防止线协议内部演进再次被公开 API 锁死。
- 将 Source Generator 专用桥接钩子统一收拢到 `SharpLink.Abstractions.Generated` 命名空间（ABI v6），配合 8B `routeId`、无手动 `Prepare` 与编译期纯数据 Schema；目标使普通业务可见的 `SharpLink.Abstractions` 公开 API 表面缩减 **40%–50%**。

### 2.4 统一运行时动态配置更新契约
- 清理 `Update*`（抛异常版）与 `TryUpdate*`（返回 `SharpLinkRuntimeConfigurationUpdateResult` 结构化结果版）双轨并存问题，统一采用结构化结果返回风格（与 `AddClusterAsync` / `ReplaceClusterAsync` 一致）。

---

## 3. 传输抽象升级：`ITransportConnection` 可选能力接口

保持基础 `ITransportConnection`（`Input: PipeReader`, `Output: PipeWriter`）简洁，同时定义两个可选能力扩展接口（普通自定义传输无需实现，零实现负担）：

1. **`IVectoredWriteTransport`**：
   - 允许 `SendPump` 直接以 scatter-gather（多段 `ReadOnlyMemory<byte>` 批次）提交已序列化帧，消除高并发写合并时的二次连续内存拷贝；
   - 让 `SocketTransport` 与 `QuicSessionConnection` 绕开额外中间 `ArrayBufferWriter` 复制与每帧 `CreateLinkedTokenSource` 开销。
2. **`IMultiLaneTransport`**：
   - 暴露多优先级通道提交能力（对齐 RFC-001/RFC-002 的 `Control / UnaryResponse / Request / BulkStream` 车道模型）；
   - 为未来 `SharpLink.Transport.Quic` 转正时将高优控制/Unary 与大流映射到独立 QUIC Stream 预留稳定契约，避免二次破兼容。

---

## 4. 核心运行时三大内部架构重构

### 4.1 流式子系统大一统（消灭跨对象租约交接竞态）
- **现状痛点**：`PooledAsyncStreamDispatcher.cs`（1,622 行）+ `StreamManager.cs`（1,227 行）+ `PreAdmissionStreamDispatcher.cs`（1,159 行）+ `StreamFlowController.cs`（901 行）合计近 5,000 行；“准入前缓冲对象”向“准入后正式对象”交接 lease 是近期高频并发修复（`#1426`、`#1441`、`#1446`、`#1460`）的主要来源。
- **4.0 重构**：
  - 将 `PreAdmissionStreamDispatcher` 与 `PooledAsyncStreamDispatcher` 合并为**单一流状态机的两阶段迁移（`PreAdmitted → Active → Draining → Closed`）**，取消跨对象所有权转移；
  - 对称化流管理以同时服务 Peer RPC 双向流，并严格执行 Exp 2 实证沉淀的 **“`StreamComplete` 与同流 `StreamData` 共享 FIFO 车道”** 铁律。

### 4.2 `PendingRequestTable` 下沉至 `SharpLink.Runtime` + 可缩容分页（闭环 Issue `#1103`）
- **对称下沉**：从 `SharpLink.Client` 下沉为 `SharpLink.Runtime` 中的对称 `OutboundPendingTable`，原生支持 Dialer（奇数 ID）与 Listener（偶数 ID）按 `reqId >> 1` 映射槽位。
- **可缩容按需分页**：在保留单槽快路径（`_inlineSlot`）基础上，分页目录支持突发按需分配页、空闲排空后自动回收空页，彻底消除千级长连接退出单槽后的永久大表 RSS 滞留（正式闭环 [Issue #1103](https://github.com/SunSi12138/SharpLink/issues/1103) M02）。
- **M01 DTO 快照池有界化**：为生成器 `__snapshotPool` 补齐单池上限与总预算护栏。

### 4.3 统一客户端拓扑引擎 & 清零 `baseline.json` 巨石豁免
- 将高度重复的单连接固定拓扑、`SharpLinkClient.StaticCluster.cs`（843 行）和 `SharpLinkClient.DynamicCluster.cs`（1,005 行）收敛为统一的 **Endpoint Topology Engine**（自然融合 4.0 握手自动绑定与定向 `IPeerSession`）。
- 拆分 [baseline.json](file:///home/sunsi/codex/SharpLink/eng/maintainability/baseline.json) 中遗留的 13 个 `>800` 行源码豁免文件（含 1,923 行的 `SharpLinkAdmissionController.cs`、1,134 行的 `AdmissionStateKernel.cs`、1,107 行的 `SharedMemoryPipelines.cs` 等），实现 4.0 源码全量满足 `<= 800` LOC 门禁。

---

## 5. 验收与守门要求

1. **迁移指南**：提供完整的 `3.x → 4.0` 迁移清单（含 Builder 重命名、拦截器迁移、去手动 `Prepare` 适配）。
2. **性能与分配底线**：4.0 全量 48+ 分配矩阵与 6 项 `allocation-budgets.json` 均不得弱于 `3.2/3.3` 基线；千级并发连接空闲 RSS 相比 3.x 显著下降（提供 `#1103` 实测闭环证据）。
3. **可维护性门禁**：`eng/maintainability/baseline.json` 的 `source` 豁免清零。
