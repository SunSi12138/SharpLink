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

直接创建返回资源句柄，替换、移除和策略更新返回 `ChangeReceipt`。成功句柄可读取 `RegistrationId` 与 `Revision`。回执保存 OperationId、发布者 Epoch、新 Revision、旧资源的 `Retirement` 和需要刷新的范围。未指定 expectedRevision 时，操作以开始时捕获的修订为前提。所有者变更或者提交前修订变化返回 Conflict，禁止自动覆盖。

- 简明入口将预期拒绝映射为带稳定 Code 的 `RpcChangeException`。自动化通过相应 `Try…Async` 获得 `ChangeResult<T>`。二者调用相同的提交逻辑。无效参数、编程错误和调用方取消继续使用明确异常。
- 取消在提交点前生效则撤回候选并释放暂存资源。提交与取消以同一个裁决点排序。提交胜出必须交付句柄或回执，不能把已经发布的创建伪装成取消。外部观察者可以用 OperationId 查询最近的有限记录，超出保留范围返回 Unknown。
- `Retirement.WaitAsync(ct)` 只取消观察。宽限期耗尽触发合作取消，并报告 RemainingCalls、RemainingStreams、ReferencesReleased；仍持租约时另有 `WhenReleased` 表示实际归还。禁止用超时强制释放在用对象。`DisposeAsync` 触发移除并等待本地清理，已有移除则复用任务。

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
