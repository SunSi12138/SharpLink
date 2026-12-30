# 多集群与动态模块

## 静态多集群路由

多集群协调器为每个集群维护一个独立的子客户端。应用侧导入 `SharpLink.Client` 和 `SharpLink.Abstractions`。下例将订单和支付契约分别放入两个程序集。应用项目引用这两个程序集。

[订单契约程序集](../demo/MultiCluster.Orders.Contracts/OrdersContracts.cs)声明订单路由。

```csharp
using SharpLink.Sdk;

[assembly: SharpLinkClusterContractAssembly("orders", typeof(MultiCluster.Orders.Contracts.IOrdersService))]
```

[支付契约程序集](../demo/MultiCluster.Payments.Contracts/PaymentsContracts.cs)单独声明支付路由。

```csharp
using SharpLink.Sdk;

[assembly: SharpLinkClusterContractAssembly("payments", typeof(MultiCluster.Payments.Contracts.IPaymentsService))]
```

在应用中为每个集群配置相应的地址。

```csharp
var client = SharpLinkMultiClusterClientBuilder.Create()
    .UseRequestTimeout()
    .AddCluster("orders", child => child.UseTcp("127.0.0.1", 19091))
    .AddCluster("payments", child => child.UseTcp("127.0.0.1", 19092))
    .Build();
```

Coordinator 也必须显式选择 child Client 的 request-timeout policy。`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 明确关闭 fallback；slot 配置委托仍可为该 child 显式覆盖 coordinator policy。运行时 Add/Replace 同样继承当前 coordinator policy，除非对应 child 配置覆盖它。

静态路由按契约所在程序集确定。每个契约程序集只能归属一个集群，集群名区分大小写。需要不同目的地时拆分契约程序集，参见[多集群示例](../demo/MultiCluster/Program.cs)。

默认最多 16 个集群，总配置连接预算为 64，所有子客户端合计最多同时发起 4 次物理拨号。可配置上限分别为 256、16,384、64。`MaxConcurrentClusterConnects` 限制传输工厂的并发建连尝试，首次连接、重连、扩池和替换候选共享配额。已建立的连接不占用拨号名额。没有静态路由的集群必须显式设置 `AllowDynamicContracts = true`。

## 生命周期隔离

Coordinator 的 canonical lifecycle 是 `StartAsync / WaitForReadyAsync / WaitForShutdownAsync / StopAsync`。`StartAsync` 只启动本地 child runtime，不把远端 readiness 混入生命周期；`WaitForReadyAsync()` 可以等待当前所有 slot，`WaitForReadyAsync(cluster)` 可以只等待指定 slot。兼容 `ConnectAsync` 仍提供 legacy all-required-slots connection operation，但不会定义 coordinator lifecycle。

一个 slot 的连接/Resolver/Breaker 状态不与其他 slot 共享。`CreateProxy<TContract>` 根据路由快照选择唯一 slot；缺失或冲突路由立即失败，不做猜测或广播。

## 运行时 slot 生命周期

Client 包为 `ISharpLinkMultiClusterClient` 提供完整 slot mutation 扩展。配置委托仍然是普通
`SharpLinkClientBuilder`，因此 TCP、UDS、NamedPipe、SharedMemory、自定义 transport、静态 endpoints、
DNS/dynamic resolver、连接池、负载均衡、认证、重试和拦截器均按普通子客户端规则冻结。

以下示例假设协调器已通过 `StartAsync` 启动。Add、Replace 和 Remove 分别返回结构化结果，请用 `Succeeded` 和 `FailureCode` 判断是否继续。

```csharp
SharpLinkClusterAddResult add = await client.AddClusterAsync(
    "search",
    child => child
        .UseTcp("127.0.0.1", 5201)
        .UseConnectionPool(pool =>
        {
            pool.MinConnections = 2;
            pool.MaxConnections = 8;
        })
        .UseRetry(),
    slot => slot.AllowDynamicContracts = true,
    cancellationToken);

if (!add.Succeeded)
{
    Console.Error.WriteLine(add.FailureCode);
    return;
}

// 本地路由已发布。要立即发起 RPC，先等这个子客户端就绪。
await client.WaitForReadyAsync("search", cancellationToken);

SharpLinkClusterReplacementResult replacement = await client.ReplaceClusterAsync(
    "search",
    child => child.UseDnsEndpoints(
        "search.internal",
        5201,
        SharpLinkTransportFactories.Sockets()),
    TimeSpan.FromSeconds(30),
    cancellationToken);

if (!replacement.Succeeded)
{
    Console.Error.WriteLine(replacement.FailureCode);
    return;
}
if (replacement.Published && replacement.ForcedStop)
    Console.WriteLine("新集群已发布，旧客户端仍在清理。");

// 仅在决定撤销此路由时执行。
SharpLinkClusterRemovalResult removal = await client.RemoveClusterAsync(
    "search", TimeSpan.FromSeconds(30), cancellationToken);
```

运行时更改集群时，`SharpLinkClusterMutationFailureCode` 可区分以下拒绝原因。

| Code | 含义 |
| --- | --- |
| `AlreadyExists` | Add 的 key 已发布 |
| `NotFound` | Replace/Remove 的 key 不存在 |
| `Busy` | 另一个 lifecycle/control-plane operation 正占有 mutation boundary，或当前处于不允许该 mutation 的过渡状态 |
| `LifecycleClosed` | coordinator 已进入 Draining/Stopped/Faulted，或在 publication 前开始关闭 |
| `RouteConflict` | Add 的 contract route 与已发布 route 冲突 |
| `CapacityExceeded` | cluster 数、稳态连接预算或 bounded transition budget 超限 |
| `UnsupportedByImplementation` | 客户端实现没有提供 `SharpLink.Client.ISharpLinkMultiClusterMutationControl` 能力 |
| `CandidateUnavailable` | Replace candidate 在 publication 前无法达到远端可用边界；旧 generation 保持 authoritative |

`None` 只表示没有 expected rejection。`Message` 是人类可读诊断，不是稳定的程序分支 contract。
Programmer error（例如非法参数）、caller cancellation、builder/configuration/manifest 错误以及内部 invariant/unexpected failure 仍然通过异常传播，不会被压成 catch-all result code。

三个操作串行化，但候选构建、远端连接和旧资源清理都不持有 coordinator 的同步锁。状态与事务语义如下：

| Coordinator lifecycle / connectivity | Add | Replace | Remove |
| --- | --- | --- | --- |
| `Created` | 本地构建并发布未启动/未连接 slot | 原子替换未连接 slot | 撤销快照并释放 slot |
| `Starting` 或纯 legacy `Created + Connecting` | `Busy` | `Busy` | `Busy` |
| `Running`，aggregate `Connecting` | 启动 child 后可提交 publication；不等 Ready | `Busy` | `Busy` |
| `Running`，aggregate `Ready / Degraded` | child `StartAsync` 后原子发布；readiness 独立收敛 | candidate `Start/Connect` 成功后才 swap | 先撤销 route，再停止旧 child |
| `Draining / Stopped / Faulted` | `LifecycleClosed` | `LifecycleClosed` | `LifecycleClosed` |

公开的 clusters、routes 和稳态连接预算属于同一个不可变快照，并通过一次原子写入发布。Add 的 publication commit point 是 local validation、candidate start、route/budget revalidation 全部完成之后；它不读取 candidate readiness，因此远端首次 dial/handshake 失败不会把一个已合法提交的 Add 变成失败。`WaitForReadyAsync(cluster)` 是单独的 readiness primitive。

Replace 保持 availability-first：candidate 必须先满足现有 connect/ready 边界才会 swap。若 candidate 无法可用，返回 `CandidateUnavailable` 且 `Published = false`；旧 slot/route 保持不变。若 swap 已提交，则 `Succeeded = true`、`Published = true`，旧 child 是否已在 `gracefulTimeout` 内释放由 `ReferencesReleased` / `ForcedStop` 独立报告。也就是说 `ForcedStop = true` 不等于 replacement rollback。

Remove 的 `Succeeded = true` 表示 slot/route 已从 public snapshot 撤销；`ReferencesReleased` 表示旧 child 是否在 `gracefulTimeout` 内完成释放，`ForcedStop = true` 表示 cleanup 超出 bounded wait、但仍继续由 coordinator 持有。`NotFound`、`Busy`、`LifecycleClosed` 在撤销前返回 structured rejection，不污染快照。

调用方 cancellation 在 Add publication / Replace swap / Remove unpublish 之前仍以 `OperationCanceledException` 传播并保持原 authoritative snapshot；提交后的 cancellation 只取消调用方对 cleanup 的等待，已提交的 mutation 不会回滚，cleanup 继续由 coordinator 跟踪。

### 代理与端点更新

- 添加集群后，`client.CreateProxy<T>()` 选择当前子客户端。需要立即访问服务时，先等待 `WaitForReadyAsync(cluster, cancellationToken)`。普通代理首次远程调用可按需绑定，也可用 `proxy.PrepareAsync(...)` 提前校验。调用入口是 `proxy.Service`。
- 替换集群后，请重新创建代理。原代理继续指向旧客户端，不会自动迁移。旧客户端开始停止后将拒绝新请求。移除集群后，已撤销的路由不能再用于创建代理。
- `UseCluster(...)` 配置一个子客户端内部的多个端点。DNS 或动态解析器更新端点时无需替换整个子客户端。要替换固定传输或静态端点列表，可以使用 `ReplaceClusterAsync`。

## 动态程序集注册

4.1 将单端动态注册放在可选接口 `SharpLink.Abstractions.Capabilities.ISharpLinkAssemblyRegistry` 上。内建客户端和服务端都提供该接口。第三方实现和包装器只需实现自己支持的能力。即使包装了内建端点，也要由包装器明确选择是否开放动态注册。

以下示例在同一个服务端依次注册、替换和注销两个已加载的程序集。客户端采用相同的检查方式。

```csharp
using SharpLink.Abstractions.Capabilities;

if (server is not ISharpLinkAssemblyRegistry registry)
    throw new NotSupportedException("This server does not support dynamic assemblies.");

var added = registry.RegisterAssembly(original);
if (!added.Succeeded)
    throw new InvalidOperationException(added.Error?.Message);

var grace = TimeSpan.FromSeconds(30);
var replaced = await registry.ReplaceAssemblyAsync(original, replacement, grace, ct);
if (!replaced.Succeeded)
    throw new InvalidOperationException(replaced.Error?.Message);

// 在应用确认替代版本也可以退场后执行。
var removed = await registry.UnregisterAssemblyAsync(replacement, grace, ct);
Console.WriteLine($"Original released = {replaced.ReferencesReleased}, replacement released = {removed.ReferencesReleased}");
```

保留注册时使用的确切 `Assembly` 实例。替换成功后，即使原代仍在排空，新代也已经发布。只有对应的 `ReferencesReleased` 为真且应用释放自身引用后，才能回收该代加载上下文。NativeAOT 下内建端点的动态注册会返回 `PlatformNotSupported`。

多集群协调器仍按集群键调用 `clusters.RegisterAssembly(cluster, assembly)` 等方法。子客户端未提供注册能力时，注册和替换返回 `InvalidObjectState`，注销不存在的注册会返回 `ReferencesReleased = false`。

动态模块由 generated Manifest 描述 contract、service、Codec 和 cluster route。注册流程先验证版本、依赖闭包、contract id、schema/wire identity 和路由所有权，再原子发布 snapshot。

替换时先验证并发布新一代，旧一代进入排空。已获准执行的调用继续使用旧服务和 Codec。已有客户端绑定不会自动改指向新一代。保留本地契约时，可以重新准备代理，或用[原生版本协调](coordinated-version-change.md)在同一物理连接恢复获准路由。若客户端也替换了契约程序集，须用新代类型重新创建代理。注销等待活动调用、流和 adapter scope 释放；超时单独报告。

## 远端 wire contract 可见性

本地 `RegisterAssembly` / `ReplaceAssemblyAsync` 成功不代表另一条已 Ready 连接已收到新的 ContractManifest。
调用方可以从生成的 Manifest 取得 `Contracts[].ContractId` 和 `RpcAssemblyHash`，显式等待远端契约可见，再预热代理。Manifest 描述符位于 `SharpLink.Abstractions.Generated`，`WaitForRemoteContractAsync` 扩展位于 `SharpLink.Abstractions`。

```csharp
await client.WaitForRemoteContractAsync(contractId, expectedHash, cancellationToken);
var proxy = client.CreateProxy<IContract>();
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);
```

普通屏障在所有当前 Ready 连接都广告目标 ID 和完全相同哈希时完成，至少需要一条 Ready 连接。
缺少 contract 继续等清单；存在但哈希不同立即 `FailedPrecondition`，不重试 RPC 或异常文本。
如果业务明确发起旧 wire identity 到新 identity 的替换，可使用额外 `previousRpcAssemblyHash`
参数的重载。只有完全匹配的旧哈希允许等待传播，任何第三种哈希仍立即拒绝；调用方的取消
只结束自己的等待。初次等待加入连接生命周期，重连重新观察新连接的清单，停机终止等待。
注销后的缺失合同等待后续注册或取消，不保留代理、Type 或 Assembly。

多集群可调用 `clusters.WaitForRemoteContractAsync(cluster, contractId, expectedHash, cancellationToken)`，只等待目标 slot。
每条连接独立按 manifest generation 排序，不能比较不同连接的 generation。屏障成功只证明当前已看到匹配的 ID/hash，
不会锁定实现版本，也不会建立绑定。`CreateProxy` 在本地同步执行。缺少可用路由时，普通代理可按需绑定。若设置了 `RpcProxyOptions.RequireExplicitPreparation = true`，请在路由失效后重新调用 `PrepareAsync`。详见[选择契约绑定时机](resilience.md#选择契约绑定时机)。

## 应用自定义的跨端 generation 清单

单端的 `ISharpLinkAssemblyRegistry` 不负责驱动另一个 endpoint 升级。已有连接上的 prepared route 换代使用 [Core 版本协调](coordinated-version-change.md)。如果还需要交换应用自定义的部署清单，可在应用里定义独立的 [部署清单 RPC](generation-control.md)。

任一端收到 peer 的新 snapshot 后，都只在本地比较 local/peer generation，再由自己的 provider 决定是否 stage/validate/activate/drain。远端没有 Stage/Activate RPC，也不能直接改变本端状态。应用清单使用 [Protocol v3](protocol-v3.md) 上的普通 RPC，不传输程序集文件。JIT 可在本地映射到 collectible ALC + assembly registry，NativeAOT 则由本地 provider 返回 process replacement required。

## AssemblyLoadContext 所有权

要真正卸载插件，插件及其依赖必须位于 collectible `AssemblyLoadContext`，且应用不能保留：

- `Assembly`、`Type`、delegate 或生成 proxy 的强引用；
- service singleton、DI scope 或未完成调用；
- Codec/Adapter scope；
- Route/Manifest snapshot；
- 后台任务或事件订阅。

NativeAOT 不支持运行时加载未知插件，动态模块只适用于 JIT 部署。静态多集群路由和预编译 Manifest 可用于 NativeAOT。

## 验证

动态模块的 runnable 证据位于 `test/SharpLink.DynamicContracts`、`SharpLink.DynamicServices`、`SharpLink.RollbackPlugin` 和 `RuntimeAssemblyIntegrationTests`，覆盖注册、冲突、替换、调用排空、取消、回滚、cleanup failure、弱引用与 collectible ALC 回收。

运行时 slot 的 unit 与真实 TCP 证据位于 `test/SharpLink.UnitTests/Client/SharpLinkMultiCluster*Tests.cs` 和 `RuntimeMultiClusterIntegrationTests`，覆盖 Created/Running 状态、Add publication 与 readiness 解耦、structured expected rejection、Replace ready-before-swap、publication-vs-cleanup 结果、取消/Stop race、预算、Proxy 一次绑定、Add/Replace/Remove 和删除后的资源释放结果。

## 生成代码与部署兼容性

4.1 要求 Generated API 6，精确 ABI 标识为 `sharplink-4.0-api6-route64-schema-v1`。请用匹配的 4.1 SDK 重新生成契约、服务和插件。在构造 Manifest 前，运行时会校验生成代码的版本和标识。手写生成器接口、Manifest 或 Stub 时导入 `SharpLink.Abstractions.Generated`。4.1 的业务代码通过[可选注册接口](#动态程序集注册)管理本地动态程序集。

`ReferencesReleased` 仅表示框架持有的引用已释放。卸载 ALC 前还要释放应用自身持有的程序集、类型和代理引用。部署和兼容性要求见[迁移到 4.1](migration.md)。
