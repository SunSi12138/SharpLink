# RFC-005　SharpLink 4.0 公开 API 与运行时架构

SharpLink 4.0 已采用统一的客户端 Builder 命名、强类型拦截器、Generated API 6 和结构化配置发布结果。运行时调整集中在流的所有权、待完成调用的存储、传输能力与端点拓扑。应用升级步骤见[迁移指南](../../migration.md)。

## 1. 设计动机

3.x 同时保留多套拦截器入口，生成器与普通应用使用的类型也混在一起。两端引入反向调用后，重复维护客户端和服务端的调用状态会扩大兼容与并发风险。连接数上升还会放大待完成调用表和生成代码池的常驻成本。

4.0 利用主版本边界集中调整公开接口。内部重构以资源归属、并发状态和可验证的生命周期为边界，优先复用两端共有的实现。

## 2. 已采用的公开接口

### 2.1 Builder 与连接

`SharpClientBuilder` 更名为 `SharpLinkClientBuilder`，服务端和多集群入口仍为 `SharpLinkServerBuilder`、`SharpLinkMultiClusterClientBuilder`。普通代理默认可在首次调用时绑定。需要固定启动条件或显式准备时，按 [RFC-001](./RFC-001-protocol-v3-and-auto-binding.md) 配置。

拨号端可通过服务端包提供的 `AddService<T>()` 扩展注册回调。监听端通过 `EnablePeerRpc()` 打开反向调用能力，使用 `IPeerSession.GetProxy<T>()` 定向调用。身份、准入和排空边界见 [RFC-002](./RFC-002-peer-rpc.md)。

### 2.2 拦截器

客户端和服务端统一通过 `AddInterceptor` 注册 `ISharpLinkInterceptor` 或 `SharpLinkInterceptorRegistration`。旧的客户端、服务端、Unary、请求和响应拦截器分别按职责迁移。

| 行为 | 对应接口或注册方式 |
|---|---|
| 包围调用、短路或改变传递值 | `InvokeAsync<TRequest, TResponse>` 或 `Around` 系列 |
| 变换普通请求或成功响应 | `OnRequest`、`OnResponse` 配合 `Request`、`Response` |
| 逐项变换输入、输出流 | `RequestMessages`、`ResponseMessages` |
| 观察实际完成状态和响应元数据 | 调用下游前通过 `next.Observe()` 获取可保留的观察对象 |

同一阶段最多调用一次 `next.InvokeAsync`，并返回或等待其结果。ACK 与 OneWay 使用 `SharpLinkNoResponse`，本地完成 OneWay 不代表远端执行成功。输出流的结果是可枚举对象，实际结束还需观察消费或释放过程。

### 2.3 生成代码与线协议

Generated API 为 6，ABI 标识为 `sharplink-4.0-api6-route64-schema-v1`。生成器专用契约通道、Stub、服务桥与清单描述符集中在 `SharpLink.Abstractions.Generated`。版本协调与灰度路由模型放在 `SharpLink.Abstractions.Versioning`，可选的控制与就绪能力提供者放在 `SharpLink.Abstractions.Capabilities`。普通调用方可继续使用根命名空间的扩展。帧解析和载荷编解码实现收为内部类型。

运行时在构造清单前检查生成代码身份。升级时要以匹配版本重新生成并编译契约、代理、服务及插件。进程内 ABI 校验、连接协议版本和方法签名兼容检查分别处理，不能互相替代。

### 2.4 运行时配置发布

原有成对的配置接口收敛为返回 `SharpLinkRuntimeConfigurationUpdateResult` 的更新操作。例如客户端用 `UpdateRequestTimeout` 替代 `TryUpdateRequestTimeout`，服务端 `UpdateAdmissionControl` 保留名称并返回结果。调用方应检查 `Succeeded` 和 `FailureCode`，区分发布冲突与生命周期关闭。

参数错误、取消和内部故障仍可能抛异常。独立操作如 `TryReplaceInterceptors` 保留原名。集群增删改使用各自的结果类型。

## 3. 传输能力与实现范围

本节记录 4.0 的实现。4.1 的反向 Peer 将完整帧提交给物理会话，由物理发送泵选择写入方式，见[发送顺序与传输扩展](../../architecture-runtime.md#发送顺序与传输扩展)。独立的 [QUIC 四流实验](../../../experiments/SharpLink.Transport.Quic/README.md#四流实验)通过会话序号恢复交付顺序，需要两端显式启用。

`ITransportConnection` 继续通过 `PipeReader` 和 `PipeWriter` 暴露输入输出。普通自定义传输无需实现以下扩展。

- **已采用分段写入。** 发送泵检测 `IVectoredWriteTransport`，按顺序提交多段缓冲区并等待刷新结果。明文 Socket 和反向 Peer 逻辑传输提供相应实现。其他传输可继续使用普通管道。
- **多优先级通道。** 发送泵把相邻的同级完整帧交给 `IMultiLaneTransport.WriteLaneAsync` 或 `WriteLaneVectoredAsync`，串行提交每组并按实际写入结果结算回执。传输须向对端 `Input` 提供全局有序的帧序列。独立且没有重排的 QUIC 流不满足该约束，实验传输未启用这一能力。

## 4. 已采用的运行时设计

### 4.1 入站流的所有权

`PreAdmissionStreamDispatcher` 在准入前后保留同一条入站路由，依次管理 `PreAdmitted`、`Active`、`Draining`、`Closed` 阶段。准入前可以有界保留原始输入。提前到达的 EOF 按 FIFO 排在已收元素之后，激活后再按顺序交付。

`PooledAsyncStreamDispatcher` 继续承载可池化的强类型消费状态。`StreamManager` 管理路由和排空，`StreamFlowController` 管理信用与等待。消费方结束后仍可能有迟到帧，应按原路由结算信用并释放缓冲。发送端保持同一流的数据与终止帧有序。

### 4.2 待完成调用与快照池

`SharpLink.Runtime` 的 `OutboundPendingTable` 供两个调用方向使用。索引计算先将请求 ID 右移一位再取掩码，完整 ID 仍用于匹配调用。低并发时保留内联槽，容量扩展后按需挂接每页 256 个槽位的存储。

并发注册、扫描和完成期间，页引用保护正在访问的存储。空页可以脱离目录，短时空闲保留热页及有限的备用页，避免突发流量反复分配。该策略预期降低持续保留的数组容量，实际进程常驻内存还受运行时和负载影响。

生成 DTO 的 `RpcGeneratedSnapshotPool` 同时受单池槽位上限和共享字节预算约束。清单分别持有自己的池，共享数值预算，避免跨清单持有可卸载程序集对象。

### 4.3 客户端拓扑与源码边界

静态端点和解析器管理的动态端点通过 `EndpointTopologyEngine` 共享选择、准入、拨号预算和连接发布规则。各自保留端点所有权与恢复逻辑。固定连接池复用拨号逻辑，继续直接选择连接。连接就绪、契约授权与已准备代理的选择集合分别维护。

流管理、准入控制、共享内存管道和 Builder 按职责拆分源文件。文件规模由[可维护性规则](../../../eng/maintainability.md)及[基线](../../../eng/maintainability/baseline.json)约束。

## 5. 验收标准

1. 以公开 API 清单、独立包消费者和旧版生成代码拒绝场景验证 ABI 边界。核对迁移后的拦截顺序、短路、流元素变换及配置发布失败。
2. 对普通管道和分段写入分别验证帧顺序、部分写入、取消及关闭后的缓冲归还。覆盖准入前 EOF、激活与取消并发、迟到数据和重复终止。
3. 对两种请求 ID 奇偶性验证注册、完成、超时和迟到响应。比较单槽、突发扩容和排空后的挂接页数、池预算、常驻内存与分配。
4. 验证固定池、静态端点和动态拓扑在扩缩容、换址、排空期间的选择和绑定行为。策略更新不得将固定代理迁移到另一条连接。
5. 按仓库分配门禁和可维护性规则验收。生产源码的目标为每个文件至多 800 行且无超长豁免，测试代码按独立规则检查。
