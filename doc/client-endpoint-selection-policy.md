# Client endpoint-selection policy

客户端可在运行时切换端点选择策略（[Issue #591](https://github.com/SunSi12138/SharpLink/issues/591)）。新策略从下一次选路开始生效，已发出的请求和已打开的流仍留在原连接。

## Scope

多端点静态集群和动态解析器集群支持端点选路。固定传输和仅有一个静态端点的客户端只在本端点的连接池内选连接。

`client.GetProxy<IOrders>()` 默认在准备契约时选定一条连接。只要这条路由仍可用，后续调用就复用它。更新策略不会让这个代理在每次调用时重新选路。

要在多个已准备的端点之间分配调用，请导入 `SharpLink.Abstractions`，为代理开启 `BalancePreparedEndpoints`。以下示例假设客户端已连接，应用已定义订单契约 `IOrders`。

```csharp
var orders = client.CreateProxy<IOrders>(new RpcProxyOptions
{
    BalancePreparedEndpoints = true
}).Service;
```

均衡代理在每次发送尝试时按策略选择具有可用契约路由的端点。新连接何时可以参与选路，见[自动准备新连接](resilience.md#自动准备新连接)。

内置策略有以下四种。

- `PowerOfTwoChoices`
- `Random`
- `RoundRobin`
- `LeastPending`

自定义选路时实现同步接口 `ISharpLinkEndpointSelector`。`SharpLinkLoadBalancingStrategy` 只列出内置策略，不支持运行时扩充枚举。运行中可以在内置策略和自定义选择器之间切换，也可以替换自定义选择器实例。

## Configuration surface

构建时用 `builder.UseLoadBalancing(SharpLinkLoadBalancingStrategy.PowerOfTwoChoices)` 指定内置策略，或用 `builder.UseEndpointSelector(mySelector)` 指定自定义选择器。在同一个构建器上同时配置两者会抛出 `InvalidOperationException`。

导入 `SharpLink.Client` 后，可以在 `ISharpLinkClient` 上读取和更新策略。以下两次更新先选用内置策略，再切换到应用提供的 `mySelector`。

```csharp
if (client.TryGetEndpointSelectionPolicySnapshot(out var before))
    Console.WriteLine(before.Generation);

var builtIn = client.UpdateLoadBalancing(SharpLinkLoadBalancingStrategy.LeastPending);
if (!builtIn.Succeeded)
    Console.Error.WriteLine(builtIn.FailureCode);

var custom = client.UpdateEndpointSelector(mySelector);
if (!custom.Succeeded)
    Console.Error.WriteLine(custom.FailureCode);
```

`TryGetEndpointSelectionPolicySnapshot` 在固定端点或客户端未提供该能力时返回 `false`。成功时，`SharpLinkEndpointSelectionPolicySnapshot` 包含代次、策略类别和适用的内置策略。重复发布当前内置策略或同一个自定义选择器实例不会增加代次。

## Physical-attempt capture boundary

均衡代理每次进入集群选路时，`GetReadyConnection` 分别读取两份快照。

1. 当前处于 Ready 状态的端点列表。
2. 当前选路策略及其代次。

同一次尝试中，如果端点未通过准入检查或连接已不可用，客户端会排除该端点，并沿用这两份快照重新选择。即使此时应用更新了策略，本次尝试也只使用原来的选择器。

后续重试如果需要重新选路，会重新读取快照，此时可以使用新策略。

端点列表和策略独立更新。动态解析器负责变更端点及其版本，切换策略不会增删端点或触发重连。

## Built-in state

`RoundRobin` 和 `LeastPending` 的游标由客户端拓扑保存。切换策略后再切回来会复用原来的游标，无需迁移或为各代策略分别保存游标。

应用负责自定义选择器的状态和释放。替换实例时框架不会迁移状态或释放旧实例。仍在选路的调用可能继续使用旧实例，请等这些调用完成后再释放。

## Lifecycle

策略发布与客户端生命周期变更串行执行。客户端开始排空、停止或因故障关闭后，更新会返回 `LifecycleClosed`。读取当前策略快照无需加锁。

在 `ConnectAsync` 之前更新策略不会启动拨号、解析器或重连任务。

## Hot-path cost

进入集群选路时，客户端通过一次 `Volatile.Read` 取得策略引用。后续排除候选和重选会复用这一引用。

内置策略直接按枚举分支执行，读取策略无需全局锁或注册表查询，也无需为每次调用分配配置对象。使用自定义策略时，每次选择调用一次 `ISharpLinkEndpointSelector.Select`。一次发送尝试可能需要多次选择，选择器应快速返回。

固定拓扑和已有可用固定路由的调用会跳过集群选路。
