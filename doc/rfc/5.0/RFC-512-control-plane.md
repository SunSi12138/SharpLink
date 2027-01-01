# RFC-512　配置生命周期与变更回执

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　独立设计

统一配置生效时点、并发冲突、发布结果与排空观察。

## 把更新成功拆成可观察的阶段

服务替换、集群更新、拦截器和会话配置都可能已经在本端生效，而旧资源仍未退出。5.0 用相同的修订检查和变更回执描述这些操作。不同领域保留各自的参数和验证规则。一次提交只覆盖声明的一个域，禁止暗示跨节点原子性。

| 范围 | 例子 | 何时生效 |
|---|---|---|
| Context 固定 | 时钟、基础池、静态清单 | 构建时，修改需要新上下文 |
| Node/Endpoint 快照 | 服务目录、暴露、准入策略 | 原子交换后开始的新选择或新准入 |
| Session 协商 | 帧上限、流窗口、协议能力 | 新会话或明确握手刷新后 |
| 逻辑调用 | 截止时间、重试策略、拦截器链 | 创建逻辑调用时一次捕获 |
| 物理尝试 | 路由、压缩选择、队列许可 | 每次尝试取得，此后不可改写 |

## 公共操作的契约

直接创建返回资源句柄，替换、移除和策略更新返回 `ChangeReceipt`。成功句柄可读取 `RegistrationId` 与 `Revision`。回执保存 OperationId、发布者 Epoch、新 Revision、旧资源的 `Retirement` 和需要刷新的范围。省略更新条件时，操作以开始时捕获的修订为前提。所有者变更或者提交前修订变化返回 Conflict，禁止自动覆盖。

- 简明入口将预期拒绝映射为带稳定 Code 的 `RpcChangeException`。自动化通过相应 `Try…Async` 获得 `ChangeResult<T>`。二者调用相同的提交逻辑。无效参数、编程错误和调用方取消继续使用明确异常。
- 取消在提交点前生效则撤回候选并释放暂存资源。提交与取消以同一个裁决点排序。提交胜出必须交付句柄或回执，不能把已经发布的创建伪装成取消。外部观察者可以用 OperationId 查询最近的有限记录，超出保留范围返回 Unknown。
- `Retirement.WaitAsync(ct)` 只取消观察。宽限期耗尽触发合作取消，并报告 RemainingCalls、RemainingStreams、ReferencesReleased；仍持租约时另有 `WhenReleased` 表示实际归还。禁止用超时强制释放在用对象。`DisposeAsync` 触发移除并等待本地清理，已有移除则复用任务。

## 保存并核对更新条件

**跨节点传递、持久化或按名称重新获取句柄时，强烈建议使用 `expectedChange`。** 导入 `SharpLink` 命名空间后，服务、灰度、目标和节点策略的条件写入都可使用同名扩展方法。保存观察时取得的 `RpcChangeRevision(PublisherEpoch, RegistrationId, Revision)`。入口在准备候选前核对发布者、所有者和修订号，提交时用同一个数字复核当前修订。即使节点重启或同名资源重建后数字相同，旧条件也会返回 `Conflict`。

完整条件沿用各操作原有的参数与取消检查顺序。例如，服务替换先检查取消，再检查实例或工厂。设置灰度权重和刷新目标时，先检查权重范围或超时时间，再检查取消。即使条件已过期，这些错误也会从直接入口和 Try 入口抛出。如果入口核对时条件已失效，就不会加载服务清单、枚举拦截器或调用目标解析器。依赖这些准备步骤的校验只在条件通过后执行。

原有的 `expectedRevision` 只接收数字，假定该值来自接收者。甲、乙两节点的新服务都处于修订 1 时，把甲的数字 1 传给乙可能更新乙。数字不携带来源。不要用乙的标识和甲的数字重新拼装条件。使用命名参数 `expectedChange` 也能明确选择带完整条件的入口。`expectedChange: default` 会被拒绝。

| 修订来源 | 适用范围 |
|---|---|
| 服务、组、灰度或目标的 `RevisionStamp` | 句柄最近观察的修订。整组及局部替换共用组修订。灰度仅在对应候选仍处于暂存状态时可写。 |
| `receipt.RevisionStamp` | 回执记录的那一次提交，后续更新不会改写它。 |
| `node.AdmissionRevisionStamp` | 准入策略，从 0 开始。 |
| `node.InterceptorRevisionStamp` | 入站和出站拦截器共享，从 0 开始。 |
| `node.CompressionRevisionStamp` | 请求和响应压缩策略共享，从 0 开始。 |

```csharp
var observed = node.AdmissionRevisionStamp;
var policy = new NodeAdmissionPolicy(128, 64, 32, 8);
var result = await node.TryUpdateAdmissionAsync(policy,
    expectedChange: observed, cancellationToken: ct);
if (result.Code == RpcChangeCode.Conflict)
    Console.WriteLine("准入策略已变更，请重新核对限额。");
```

目标的 `RefreshAsync` 和 `TryRefreshAsync` 先检查本地目标的 `expectedChange`，再调用解析器。解析器返回的 `NodeTargetResolution.Revision` 只用于判断解析结果的新旧。对于过期的解析结果，直接入口返回 `null`，Try 入口报告 `Conflict`。解析器自身抛出的异常仍会传给调用方。

## 5.0 观察服务排空

`TryStageServiceAsync` 及 `TrySetWeightAsync`、`TryUpdateHealthAsync`、`TryPromoteAsync`、`TryDiscardAsync` 使用与直接入口相同的修订检查。`node.TryGetChange(operationId)` 查询最近 256 项本地记录，未找到时返回 `RpcChangeCode.Unknown`。

```csharp
var receipt = await service.ReplaceServiceAsync(next, cancellationToken: ct);
var retired = receipt.Retirement;
if (!await retired.DrainAsync(TimeSpan.FromSeconds(5), ct))
{
    Console.WriteLine($"仍有 {retired.RemainingCalls} 次调用，其中 {retired.RemainingStreams} 次为流");
    await retired.WhenReleased;
}
```

服务排空在宽限期内释放成功时返回 `true`。到期时对旧代仍在执行的原生和网关调用发出合作取消，返回 `false`。已有租约继续有效，未响应取消的处理器退出后才会释放。取消观察者仅终止本次等待。若只想等待清理，使用 `WaitAsync(ct)`。同一份回执多次超限只产生一次 `rpc.retirement.grace_exceeded` 事件。

## 验收

对每种写操作跑同一组屏障测试。让停止、第二个写者、用户取消分别落在准备前、交换前、交换后、排空中。证明没有双提交、已发布却丢失句柄、旧写覆盖新修订或锁内执行扩展回调。修订只能在相同 Epoch 内比较。提交成功后远端尚未恢复的用例必须仍可诊断。

## 4.1 设计依据

- [doc/configuration-lifetimes.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/configuration-lifetimes.md)
- [doc/control-plane-results.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/control-plane-results.md)
- [doc/session-refresh.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/session-refresh.md)
- [src/SharpLink.Abstractions/SharpLinkRuntimeConfigurationUpdateResult.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/SharpLinkRuntimeConfigurationUpdateResult.cs)
