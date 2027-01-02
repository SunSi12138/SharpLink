# RFC-503　Service 的创建、替换与移除

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-502](./RFC-502-runtime-context.md) · [RFC-512](./RFC-512-control-plane.md)

把启动前后、单契约与程序集的服务发布收敛到同一套事务。

## 一个发布入口

4.1 服务端的 `AddService(instance)` 会关闭自动注册并转调 `ReplaceService`。把这两个含义都留在一个方法中，会使运行中增加服务意外改变其他服务的可见性。5.0 从空的显式服务目录开始。生成清单只声明能力。发布动作不改变其他服务的暴露策略。

| 输入 | 创建结果 | 同一所有者可执行的动作 |
|---|---|---|
| `node.CreateServiceAsync<T>(instance, expose, …)` | `RpcService<T>` | `ReplaceServiceAsync(next, …)` |
| `node.CreateServiceAsync<T>(factory, lifetime, expose, …)` | `RpcService<T>` | 同契约切换工厂与生命周期 |
| `node.CreateServiceAsync(assembly, expose, …)` | `RpcServiceGroup` | `ReplaceServiceAsync(nextAssembly, …)` 或 `ReplaceServiceAsync<T>(instance, …)` |
| 所有服务句柄 | 同一注册标识，修订号递增 | `RemoveServiceAsync(…)` 撤销并返回排空回执，`DisposeAsync()` 幂等收尾 |

`Service` 保留在发布方法名中。`CreateProxy<T>()` 只取得出站能力。程序集若没有服务，返回 `NoServices`，仅导入契约和 Codec 见 [RFC-504](./RFC-504-module-catalog.md)。禁止把同一实例反复加入不同注册而让框架代管其释放。传入实例归调用方，工厂产生的对象按 [RFC-516](./RFC-516-hosting.md) 的创建方式管理。

## 启动前与运行中使用同一笔事务

引入 `SharpLink` 命名空间后，使用 `expectedChange` 传入完整修订。下面的整组替换沿用上次局部替换的回执。若等待排空期间另一个写者更新了该组，整组替换会报告 `Conflict`。示例中的 `await using` 适用于负责最终撤销整个注册的所有者。只负责条件更新的写者应保留原所有者对句柄的管理权。

```csharp
await using var group = await node.CreateServiceAsync(pluginV1,
    expose: Expose.On("shop"), cancellationToken: ct);
await node.StartAsync(ct);
var change = await group.ReplaceServiceAsync<IOrders>(newOrders,
    expectedChange: group.RevisionStamp, cancellationToken: ct);
await change.Retirement.WaitAsync(ct);
var next = await group.ReplaceServiceAsync(pluginV2,
    expectedChange: change.RevisionStamp, cancellationToken: ct);
```

1. 从当前快照捕获 owner、revision 和依赖。创建唯一键取 `(NodeId, ContractId)`，端点范围只是可见性过滤。同一节点要提供多个版本走 [RFC-505](./RFC-505-generations.md)。重复 Create 报 `AlreadyExists`，不得覆盖。
2. 在写锁之外验证生成描述、暴露范围、契约实例一致性与工厂配置，构造候选。准备失败回收框架取得的候选资源。程序集包含多个服务时全成或全败。
3. 在同一提交点重新核对节点状态、所有者、修订及依赖，交换不可变快照。Created 时本地可见；Starting 期间提交与开放入口串行，Running 时发布目录变更。停止先提交则拒绝。回调和等待不在写锁内。
4. 撤销旧入口并让已获租约的调用排空。对外可见的替换与旧资源释放分开观察。调用方取消及并发失败见 [RFC-512](./RFC-512-control-plane.md)。

## 单接口从创建到撤回

```csharp
await using var service = await node.CreateServiceAsync<IOrders>(
    v1, expose: Expose.On("shop"), cancellationToken: ct);
var swapped = await service.ReplaceServiceAsync(v2,
    expectedChange: service.RevisionStamp, cancellationToken: ct);
await swapped.Retirement.WhenReleased;
var removed = await service.RemoveServiceAsync(
    expectedChange: swapped.RevisionStamp, cancellationToken: ct);
await removed.Retirement.WhenReleased;
```

调用方分别在两次 WhenReleased 完成后才可释放 v1 和 v2。停止期间自动撤回不会再次触发用户对象释放。需要限制观察时长的调用方使用 WaitAsync，并检查 ReferencesReleased。若服务从自己的处理器内请求替换，只等待提交回执，将等待旧代清理的工作交给独立管理任务，防止当前调用等待自己退出。

## 组内替换规则

若一个组提供 Orders 和 Billing，替换 Orders 时要求契约与现有类型身份一致。组修订递增，只轮换 Orders 的服务代次，Billing 沿用原租约和路由。新实例的依赖随组固定到退役。后续整组替换按新清单完整构建，清除局部覆盖。禁止把子项私自拆成新所有者。旧句柄不得删除后来同名注册。

## 验收与否决条件

- 同一组服务在 Start 前后分别创建，最终目录、冲突码和暴露范围相同。组内第二项失败时第一项也不可见。
- 两个写者持相同修订竞争局部替换和整组移除，恰好一个提交。旧流继续返回旧数据，新调用使用新代，同组无关契约的路由保持不变。
- 直接接入单接口时使用生成的静态 Stub，NativeAOT 不得走程序集扫描路径。反复移除与释放后，工厂实例只释放一次，外借实例从不由框架释放。

## 4.1 设计依据

- [src/SharpLink.Server/SharpLinkServerBuilder.Services.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/SharpLinkServerBuilder.Services.cs)
- [src/SharpLink.Server/PeerRpc/SharpLinkServer.Peer.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/PeerRpc/SharpLinkServer.Peer.cs)
- [src/SharpLink.Server/ServerServiceModuleRegistry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/ServerServiceModuleRegistry.cs)
