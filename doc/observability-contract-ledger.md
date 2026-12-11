# 3.0 可观测性合同台账

迁移仅对照正式发布的 [SharpLink 2.0.3](https://github.com/SunSi12138/SharpLink/blob/4f9295ffb37ce68985051c11bfd9afc0e23166f3/doc/observability.md)，当前核对点为 [`956653f1`](https://github.com/SunSi12138/SharpLink/commit/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c)。本页索引源码中的权威名称与类型，记录保留项、实际迁移和证据边界；历史证据不因冻结而改写。运行示例见[可观测性](observability.md)。

## 2.0.3 → 3.0 决策

| 信号 | 决策与迁移 |
| --- | --- |
| Meter | **保留** `SharpLink`。相比 [2.0.3](https://github.com/SunSi12138/SharpLink/blob/4f9295ffb37ce68985051c11bfd9afc0e23166f3/src/SharpLink.Abstractions/SharpLinkTelemetry.cs)，[52 个 instruments](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L15-L142) 的 `名称／类型／单位` 逐项相同（34 Counter、10 push UpDownCounter、5 ObservableUpDownCounter、3 Histogram）；名称映射为原名→原名。声明相同不等于发射次数、标签和运行成本在所有场景相同。 |
| Activity | **保留** [`SharpLink.Client`、`SharpLink.Server` 及 `sharplink.rpc`、`sharplink.rpc.attempt`](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L11-L16)，默认 `Detailed`、`Basic` 可选。**迁移**写入使用 [`TryUpdateTelemetryDetailPolicy`](control-plane-results.md#live-telemetry-detail-policy)；旧 throwing 扩展转发，第三方不支持时写入返回 `UnsupportedByImplementation`、读取仍抛 `NotSupportedException`。 |
| ILogger | **保留** [31 个公开 EventId](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/LogEvents.cs)（[2.0.3 声明](https://github.com/SunSi12138/SharpLink/blob/4f9295ffb37ce68985051c11bfd9afc0e23166f3/src/SharpLink.Abstractions/LogEvents.cs) 逐字相同）；不从数字区间推断级别，也不把未分配公开 ID 的内部日志视作新增稳定编号。[Client 发射声明](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Client/SharpLinkClient.Log.cs) 与 2.0.3 一致，[Server 现行声明](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Server/SharpLinkServer.Log.cs#L48-L111) 保留原 ID、级别及模板；Client 1201 实为 `Information`，Server 的 dispatch failure 2101 实为 `Error`。 |
| 错误 | **保留** [`SharpLinkErrorCode` 名称及数值](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkErrorCode.cs)、`ushort DetailCode` 的按 Code 命名空间和已有数值。**新增** [`ResourceExhausted.PreparedBindingCapacity = 15`](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkErrorDetails.cs#L44-L47)，旧未知 detail 仍按该 Code 的未知细分处理，不解析消息。普通 RPC 与流终态的传递边界不同，见[错误细节](error-details.md)；控制面 Result 不是 wire error。 |
| Support snapshot | **迁移** [2.0.3 schema v1](https://github.com/SunSi12138/SharpLink/blob/4f9295ffb37ce68985051c11bfd9afc0e23166f3/src/SharpLink.Client/SharpLinkClientSupportSnapshot.cs#L142-L166) 到 [3.0 schema v2](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Client/SharpLinkClientSupportSnapshot.cs#L142-L163)，旧 JSON `connectionState` 去除；消费者分别读取 `lifecycleState`、`readinessState`、`clusterState`，按 `schemaVersion` 分支，不用任一字段替代另外两项。仍是有界、脱敏的时点诊断，不是事务快照、时间序列或调用历史。 |

## Meter：标签与计数所有者

[instrument 声明](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L24-L142) 给出精确类型、名称与单位，[记录入口](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L194-L433) 给出其标签。下面列消费时容易混用的边界，不另维护第二份 52 行声明。

| 分组 | 记录边界和标签 |
| --- | --- |
| 逻辑调用 | `started`、`completed`、`failed`、`active`、`duration` 是每端逻辑 RPC；固定标签为 `rpc.side`、数字 `rpc.sharplink.contract_id` / `rpc.sharplink.method_id`，失败和耗时另记录 `rpc.sharplink.status`。`completed` 仅成功，`failed` 含取消；不要把两个端相加当作唯一业务调用数。 |
| 生命周期和传输 | push `sharplink.connections.active` 带 `rpc.side`；5 个 `sharplink.client.endpoints.*` / `sharplink.client.connections.*` observable 无标签，轮询进程内对应当前总量，不与 push 加总。`requests.pending` 是 Client，`streams.active`、queue bytes 与传输字节无每调用标签；`By` 不是 payload item、远端应用确认或底层网络链路开销。 |
| 重试与路由 | `sharplink.client.attempts`、`sharplink.client.retries` 没有方法/endpoint 标签；按其 attempt 与重试决策入口解释，retry 不证明下一次物理发送。endpoint-admission 拒绝用 `sharplink.admission.reason`，选择失败用 `sharplink.selection.reason`。 |
| Admission 与故障 | Admission permit、queue 和 partition 是当前量；拒绝与 OneWay 丢弃用 `sharplink.admission.scope` / `sharplink.admission.reason`。协议/认证失败和晚响应按 `rpc.side`；资源拒绝用 `rpc.sharplink.resource_exhaustion_reason`，放弃调用用 `rpc.sharplink.termination_reason`，不要把这些诊断计数与逻辑失败当作互斥分桶。 |
| Shared memory 与控制面 | SHM 连接记录 side/capacity/notification backend；spill、wait、notification、cursor 按源码中的有限原因/类型。multi-cluster mutation 用 `sharplink.multicluster.operation` / `sharplink.multicluster.result`，是控制面操作，不是业务 RPC。 |

计时单位保留：`sharplink.calls.duration`、`sharplink.client.multicluster.mutation.duration` 用 `ms`；`sharplink.admission.queue.duration` 用 `s`。Push 按 instrument 订阅，不回放；observable 所有者即使无人订阅也维护当前值。注册方法复用数字标签身份不等于无限缓存或全负载零分配。

## Activity、日志与诊断边界

- [逻辑 span 和物理 attempt](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L144-L186) 保持独立。逻辑 span 有完整数据时带 `rpc.system=sharplink`、contract/method ID 及 method kind；Detailed 额外允许 Server request ID、Client lifetime source、相关 retry attempt（有完整采样数据时带 attempt 序号）。`Basic` 不关 Meter，也不覆盖应用采样器、exporter 或 logger。
- [实际采样和终态](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L439-L468)：注册 listener 只是允许咨询采样。单个 listener 的 `None` 不否决另外一个 listener 请求数据；完整 identity 标签取决于实际 Activity 的 `IsAllDataRequested`，不是 listener 是否存在。终态区分 `Ok` / `Error`，错误类型和资源耗尽原因不等于敏感正文。流的逻辑终态不证明资源已物理排空；OneWay Client 本地完成不证明对端业务成功。
- LoggerFactory 使用者自行决定最小级别、作用域捕获与导出；`SessionId`、`RequestId` 作用域和输出过滤是两件事。保留当前结构化诊断，不把普通错误消息文本、内部栈迹、Application 自定义 ILogger/Activity 字段或收集器输出形状冻结为协议。敏感字段和常规异常处理按[安全边界](security.md#日志与遥测安全)，优先使用[脱敏快照](troubleshooting.md#导出-client-support-snapshot)。

## 验证收据与仍开放项

- [定向观测集成](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.IntegrationTests/TelemetryIntegrationTests.cs) 覆盖已准备 Unary 两端、固定数字标签、真实 listener 竞争下的 None/PropagationData/全量、独立 Meter、提前放弃流为 Cancelled、部分终态顺序；[#1288 exact Extended](https://github.com/SunSi12138/SharpLink/actions/runs/48854117209) 的 Integration 为 825/825。这里的 None 是一个 listener 的决策，不是「同进程全无 Activity」的试验。
- [指标标签](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.UnitTests/Abstractions/SharpLinkTelemetryTests.cs)、[观测回调隔离](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.UnitTests/Abstractions/SharpLinkTelemetryObserverIsolationTests.cs)、[detail 代次](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.UnitTests/Telemetry/SharpLinkRuntimeTelemetryDetailPolicyTests.cs)、[快照边界](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.UnitTests/Client/SharpLinkClientSupportSnapshotTests.cs) 与 [普通连接 Warning](https://github.com/SunSi12138/SharpLink/blob/956653f16e40a4fd9ac9aabd9e8110c81b5edf9c/test/SharpLink.UnitTests/Client/SharpLinkClientLifecycleReconnectTests.cs) 都有现有正常测试。已有无 listener、observable 和 OTel 的局部资源证据见 [Meter 验证入口](observability.md#observable-meter) 及 [功能组合 smoke](../eng/perf/README.md#功能组合首批可执行-smoke)。
- **仍开放的当前合同证据**：仅有一个返回 None 的 listener 时的真实无 Activity 独立对照；尚未逐一实测所有传输/诊断 sink 的 EventId、级别和字段；各类 OneWay 拒绝、Retry 未到发送、typed interceptor、流半关闭/取消到物理排空的交叉组合仍缺完整精确计数。保留当前定义，不用这些缺项推断相同或擅改默认值。
- **留给 [#1194](https://github.com/SunSi12138/SharpLink/issues/1194) 的正式门**：冻结候选的适用平台与 JIT/NativeAOT 矩阵、完整配置组合/长期运行、高基数压力、分侧分配及同机性能/尾延迟证据，以[发版流程](releasing.md#30-完整性能验证)和 exact 候选收据为准；已有 smoke 和框架测量不能替代这些验证，也不能外推真实 OTel exporter 成本。
