# 服务发现与韧性

SharpLink 4.0 可以分别等待连接可用、端点数量达标和契约路由可用。普通调用只需连接后使用生成的代理。需要在接收流量前验证所有依赖时，请在启动过程中明确等待相应条件。

## 单 endpoint 连接池

固定端点默认只建一条连接。用 `UseConnectionPool` 设置 `MinConnections` 和 `MaxConnections`，两者取值为 1 至 64，最小值不能大于最大值。`ConnectAsync` 建立最小连接数，客户端可在负载上升时继续扩容。已经开始的调用和流固定使用原连接。

`MaxConcurrentInitialConnections` 只控制固定端点的首次建池，默认为 1，范围为 1 至 64。例如最小连接数为 5、并行度为 2，会依次启动 2、2、1 条连接。每次尝试都包含传输建连和 SharpLink 握手。并行度大于 1 时，请确认传输工厂与凭据提供程序允许并发调用。

每条成功连接可以独立进入可用连接列表。请等待 `ConnectAsync` 完成以确认整轮初始化结果。某批出错时，客户端等待已启动的尝试结束，按启动顺序选取第一个错误，释放该轮建立的所有连接。取消某个调用方的等待不会取消其他调用方共用的初始化。

运行中可以调用 `client.UpdateFixedConnectionPoolSizing(1, 1)` 将固定连接池缩至一条连接。请检查返回的 `Succeeded` 和 `FailureCode`。更新成功表示新的容量设置已生效，旧连接可能仍在排空。

## 静态端点

`UseEndpoints` 接收 1 至 64 个端点和按地址创建传输的工厂。构建时会复制端点和属性，之后修改原集合不会改变客户端。单个静态端点使用固定拓扑，多个端点使用静态集群。以下示例假定 `endpoints` 至少包含两个端点。

```csharp
builder
    .UseEndpoints(endpoints, SharpLinkTransportFactories.Sockets())
    .UseCluster(options =>
    {
        options.MinReadyEndpoints = 2;
        options.MaxConnections = 4;
        options.MaxConnectionsPerEndpoint = 2;
    })
    .UseLoadBalancing(SharpLinkLoadBalancingStrategy.PowerOfTwoChoices);
```

内置选路策略有 `PowerOfTwoChoices`、`Random`、`RoundRobin` 和 `LeastPending`。自定义选择器应同步返回当前候选列表中的有效索引，避免阻塞和额外分配。需要在准备好的连接之间分配调用时，还要在代理上启用 `BalancePreparedEndpoints`。

## 动态解析器与 DNS

`UseEndpointResolver` 接收带版本号的完整端点快照。客户端接受新版本后会发布当前拓扑，再按需要为新增端点建连，旧端点退出选路并排空。新拓扑生效时可用连接数可能暂时为零。无效快照不会覆盖上一次接受的结果。解析器应响应取消并结束监听。

`UseDnsEndpoints` 用 DNS 发现 TCP 端点。DNS 不提供应用级权重、区域或健康状态，操作系统缓存也可能影响更新时机。需要这些信息时可实现自定义解析器。

## 连接成功与拓扑就绪

固定池的 `ConnectAsync` 等待首次建池完成。多端点静态集群取得可用连接后即可返回。动态解析器接受空快照时，连接过程也可以成功完成。要在两个不同端点可用后才接收流量，请使用上面的集群配置并显式等待。

```csharp
await client.ConnectAsync(cancellationToken);
var readiness = await client.WaitForReadinessAsync(
    minimumReadyEndpoints: 2,
    cancellationToken);
```

`GetReadinessSnapshot()` 返回当前观察结果。连接可能在读取后立即改变。

| 字段 | 含义 |
| --- | --- |
| `ActiveEndpoints` | 当前拓扑内的端点数，排除已退役但仍在排空的端点 |
| `ReadyEndpoints` | 至少有一条连接可接收新调用的端点数 |
| `ReadyConnections` | 可接收新调用的连接总数，同一端点可有多条 |
| `TargetReadyEndpoints` | 固定拓扑为 1，集群为 `MinReadyEndpoints` 和当前端点数中的较小值 |
| `MeetsTarget` | 客户端已就绪、目标大于零、有可用连接且就绪端点数达到目标 |

等待不会额外扩容。固定拓扑最多等待 1 个端点，静态拓扑最多等待构建时目标，动态拓扑最多等待配置的 `MinReadyEndpoints`。空快照的四项计数均为零，`MeetsTarget` 为 `false`。动态拓扑可以继续等到未来的快照满足指定数量。

等待会启动或加入已有连接过程，重连时继续等待。取消令牌只结束本次等待。首次建连错误可直接传播，已观察到 `Faulted` 时会返回 `Unavailable`。客户端进入 `Draining` 或 `Stopped` 后等待以 `ConnectionClosed` 结束。

## 选择契约绑定时机

`client.GetProxy<IGreetingService>()` 返回生成的服务代理。默认情况下，客户端在建连时尝试为本地静态契约取得路由。首次远程调用缺少可用路由，或之前选中的连接已退役时，普通代理会按需绑定。绑定等待受本次调用的截止时间和取消令牌约束。

| 需求 | 配置或调用 |
| --- | --- |
| 每条连接都必须支持某契约 | 在客户端构建器上调用 `RequireContract<T>()`。契约缺失或不兼容时，该连接无法就绪，绑定失败报 `FailedPrecondition`。 |
| 只在建连时试探指定契约 | 调用 `RegisterContract<T>()`。远端缺少这个可选服务时仍可建连。首次显式声明会将隐式契约列表替换为显式声明列表。 |
| 省去隐式握手绑定 | 使用 `DisableImplicitContractBinding()`。显式声明仍然生效，其他契约可按需绑定。 |
| 等待多个契约可用 | 调用 `client.WaitForContractsReadyAsync(new[] { typeof(IGreetingService) }, TimeSpan.FromSeconds(5), cancellationToken)`。各契约共用这段时间。 |
| 在接流量前预热特定代理 | 使用 `client.CreateProxy<T>(options)`，等待 `proxy.PrepareAsync(timeout, cancellationToken)` 后从 `proxy.Service` 调用。 |
| 缺少路由时禁止业务调用触发绑定 | 在 `RpcProxyOptions` 中设 `RequireExplicitPreparation = true`。没有可用路由时调用报 `Unavailable`。显式构建器声明仍然有效。 |

[Protocol v3](protocol-v3.md) 优先携带必需契约。握手条目上限和帧长容纳不下的正向声明会在握手后、连接就绪前另行处理。配置限制见[握手和元数据限制](security.md#握手和元数据限制)。上述选项控制调用方希望访问的契约。服务发布和[双向 RPC 就绪通知](peer-rpc.md#等待反向服务就绪)需要单独配置。

## 自动准备新连接

默认代理选定一条连接。启用 `BalancePreparedEndpoints` 并使用按需绑定时，新连接一旦就绪，代理即可选用它在握手时取得的同一契约授权。例如，A 上的流仍在传输，扩容加入 B。若两条连接都通过了 `RequireContract<IGreetingService>()` 检查，下一次调用即可按选路策略使用 B，无需再次准备。原流继续使用 A。

严格代理和手动执行过 `PrepareAsync` 且准备成功的代理继续使用上次成功准备的集合。要扩展这个集合，或为缺少握手授权的新连接补做绑定，可再次调用 `PrepareAsync`，也可启用 `AutoPrepareNewConnections`。

```csharp
var proxy = client.CreateProxy<IGreetingService>(new RpcProxyOptions
{
    BalancePreparedEndpoints = true,
    AutoPrepareNewConnections = true
});
await client.ConnectAsync(cancellationToken);
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);
```

`AutoPrepareNewConnections` 默认关闭。单独开启它会在创建代理或通道时抛出 `ArgumentException`。同一客户端、同一本地契约注册的均衡代理和通道共享该设置和准备结果。只要其中一个启用了后台准备，另一个成功执行 `PrepareAsync` 或按需绑定后，也会启动后台准备。若已有成功的均衡准备结果，新建启用该选项的代理即可启动后台准备。首次准备失败时不会启动。固定连接模式单独保存结果，不会触发均衡准备。替换本地注册或多集群子客户端后，应重新获取代理。

后台任务按物理连接识别新成员，即使端点 ID 和地址都没变也会重新校验。整组准备成功后才发布新路由。准备期间，已有健康路由继续处理请求。没有可用路由时，普通代理可按需绑定，要求显式准备的代理会拒绝调用。

准备失败时保留上一次发布的连接组，回收本轮新取得的绑定。各契约独立退避，从 250 毫秒开始逐次加倍，最长 30 秒。契约清单不兼容时等待远端清单或就绪连接组变化。应用可以显式调用 `PrepareAsync` 查看错误或补齐当前快照中的连接。等待已有准备任务和补齐缺少的连接共用同一个截止时间。取消只结束该调用方的等待。

## 滚动刷新与断线重连

滚动刷新用新连接替换旧连接。旧连接退出新调用选路，已接收的调用仍在原连接上结束。新连接重新握手、获取凭据并绑定契约。收到 GoAway 时，客户端只排空对应的物理连接。没有剩余可用连接时会进入 `Reconnecting`，详见[客户端重连策略](client-reconnect-policy.md)。

启用双向 RPC 后，即使正向没有请求，旧连接也可能还在处理反向调用。固定池缩容和固定、静态、动态拓扑的滚动刷新在正向工作结束后，会给旧连接最多 5 秒完成反向排空和双方确认。超过这段时间仍可能丢失响应。断线或强制停止不会等待这段时间。手动排空单条连接或停止监听端时，参见[双向排空与迁移](peer-rpc.md#排空与迁移)。

## Retry

RPC 重试默认关闭。调用 `UseRetry()` 启用内置重试。它只适用于标注 `[Idempotent]` 的 Unary 方法。`UseRetry` 中的 `MaxAttempts` 包含首次调用，范围为 1 至 10。默认按 `Unavailable` 和 `ConnectionClosed` 判断是否重试。流式调用和 OneWay 不重试。

每次重试在本次调用已准备的候选中重新选路，等待和后续尝试共用原调用的截止时间。用 `UseRetryPolicy(policy)` 选择自定义策略，传入空策略会抛出 `ArgumentNullException`。再次调用 `UseRetry()` 或 `UseRetry(null)` 会切回内置策略并沿用当前重试参数。自定义 `ISharpLinkRetryPolicy` 应根据 `SharpLinkRetryContext` 同步返回决定，避免阻塞 I/O。服务可能在响应丢失前已完成业务操作，启用重试前请确认重复执行的结果符合预期。

运行中用 `client.UpdateRetry(options)` 切换到内置策略，用 `client.UpdateRetryPolicy(policy)` 或 `client.UpdateRetryPolicy(policy, limits)` 发布自定义策略。检查[发布结果](control-plane-results.md#live-client-logical-rpc-retries)的 `Succeeded`，更新成功后只影响后续调用。

## 端点准入与熔断

端点准入发生在选路之后、发起物理调用之前，适合按区域、容量或健康状态限制流量。内置熔断器按端点版本隔离，旧版本排空后对应状态一同退役。

熔断器统计基础设施故障。当样本量足够、失败率达到阈值时进入熔断状态。经过 `BreakDuration` 后允许有限数量的探测调用。业务授权失败和参数错误不应计作端点故障。

## 可运行示例

在仓库根目录运行以下命令。[Resilience 示例](../demo/Resilience/Program.cs) 启动两个 TCP 服务端，等待两个端点就绪，配置轮询、幂等重试和熔断，并验证请求到达两个节点。

```sh
dotnet run --project demo/Resilience/Resilience.csproj
```
