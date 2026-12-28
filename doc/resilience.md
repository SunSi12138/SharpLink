# 服务发现与韧性

## 单 endpoint 连接池

默认每 endpoint 一条连接。`UseConnectionPool` 可设置 `MinConnections` 和 `MaxConnections`，范围 1–64。`ConnectAsync` 建立最小连接数，压力下最多扩展到最大值。Streaming 在开始后固定到一条连接，不跨连接迁移。

固定单 endpoint 可以通过 `UseConnectionPool` 设置 `MaxConcurrentInitialConnections`，默认值为 1，范围为 1–64。
首次建池按这个上限分批，每次尝试包含传输建连和 SharpLink 握手。例如，最小连接数为 5、并行度为 2 时，依次启动 2、2、1 条连接。
设置为大于 1 的值前，请确认传输工厂与凭据提供程序允许并发调用。运行时扩池和断线重连沿用各自的调度方式。

每条成功连接独立进入可用快照。等待 `ConnectAsync` 完成可以确认整轮初始化结果。某批出错时，客户端等待已启动的尝试结束，
按启动顺序选取第一个错误，释放该轮建立的所有连接。取消某个调用方的等待不会取消其他调用方共用的初始化。

## 静态 endpoint

`UseEndpoints` 接收 1–64 个 endpoint 和按地址创建 transport 的 factory。Builder 在 `Build()` 的
Compile 阶段只枚举、复制并验证一次 endpoint；之后修改原集合或 attribute 字典不会改变 Client，
Materialize 也不会重新枚举。单个 endpoint 折叠为固定 Client 快路径；多个 endpoint 使用 cluster。
Endpoint factory 只在 Materialize 时创建，因此纯配置/校验失败不会取得它的所有权。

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

内置策略为 PowerOfTwoChoices、Random、RoundRobin、LeastPending。自定义 selector 必须同步、非阻塞，正常路径不分配，并只返回当前 Ready snapshot 的合法索引。

## 动态 Resolver 与 DNS

`UseEndpointResolver` 接收完整 snapshot，而不是增量事件。新 generation 先冻结并建立连接，再原子发布；旧 generation 排空现有调用后释放。无效 snapshot 不替换 last-good。Resolver watch 必须响应取消并最终完成。

`UseDnsEndpoints` 是内置 TCP DNS resolver。DNS 不是服务注册中心：它没有权重/区域/健康语义，TTL 和 OS resolver 行为也可能不同；需要这些能力时实现显式 Resolver SPI。

## 连接成功与拓扑就绪

`ConnectAsync` 保留各 topology 原有的 connectivity 生命周期（通常取得至少一条可用连接；dynamic accepted empty 仍按原语义成功），不等待全部目标 endpoint 收敛。需要在接流量前等待指定数量的 endpoint 可用时，显式使用 readiness API：

```csharp
await client.ConnectAsync(cancellationToken);
var readiness = await client.WaitForReadinessAsync(
    minimumReadyEndpoints: 2,
    cancellationToken);
```

`GetReadinessSnapshot()` 是无锁的瞬时观察，不是连接租约，也不保证返回后的状态继续保持。`ActiveEndpoints` 只统计当前路由拓扑；动态 resolver 已退役、仍在排空的旧 generation 不计入其中。`ReadyEndpoints` 统计至少有一条可接受调用连接的 endpoint，`ReadyConnections` 则是这些 endpoint 上所有可接受调用连接的总数。`TargetReadyEndpoints` 对固定拓扑为 1，对静态拓扑为 `min(MinReadyEndpoints, endpoint 数)`，对动态拓扑为 `min(MinReadyEndpoints, 当前 endpoint 数)`。只有 Client 状态为 `Ready`、目标大于 0、至少有一条 ready connection 且 endpoint 数达到目标时，`MeetsTarget` 才为 `true`。

等待不会提高配置的 convergence target，也不会为 caller threshold 额外扩容；从 `Created` 等尚未建立 connectivity 的状态调用时，它会先启动或加入既有 `ConnectAsync` 生命周期。固定拓扑最多等待 1 个 endpoint；静态拓扑最多等待其构建时目标；动态拓扑最多等待配置的 `MinReadyEndpoints`，因此可以跨越当前不足或空 snapshot，等待 resolver 将来发布更大的拓扑。调用方取消只取消自己的等待。`Reconnecting` 会继续等待；初始 `ConnectAsync` 失败会原样传播，如果 race 中直接观察到 `Faulted` 则以 `Unavailable` 结束；Client 进入 `Draining` 或 `Stopped` 时以 `ConnectionClosed` 结束。Resolver 接受空 snapshot 时 readiness 为 `0/0/0/0`，且 `MeetsTarget=false`，但这不会改变 `ConnectAsync` 已有的 connectivity 语义。

收到服务端 `GoAway` 时，只有旧物理连接进入排空；如果没有剩余可用连接，客户端进入 `Reconnecting`。`WaitForReadinessAsync` 等待已有的重连流程，不另起拨号。主动 `StopAsync` 仍结束等待。

`Ready` 只表示连接可用。`PrepareAsync` 校验契约并绑定路由。默认代理固定使用一条连接。设置 `RpcProxyOptions.BalancePreparedEndpoints` 后，策略在已准备的连接之间选路。扩容、重连或 resolver 更新得到的新连接默认要等下一次显式准备后才加入。

## 自动准备新连接

要在后台准备后续新增的连接，可在创建代理或契约通道时同时开启两个选项。首次准备仍需显式调用。

```csharp
var proxy = client.CreateProxy<IGreetingService>(new RpcProxyOptions
{
    BalancePreparedEndpoints = true,
    AutoPrepareNewConnections = true
});
await client.ConnectAsync(cancellationToken);
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);
```

`AutoPrepareNewConnections` 默认关闭。单独开启它会在创建代理或通道时抛出 `ArgumentException`。首次显式准备成功后，同一客户端、同一本地契约注册的所有负载均衡代理和通道共享这一设置和准备结果。固定连接的代理仍使用自己的绑定。替换本地注册或多集群 child 后，需要在新注册或新 child 上重新创建并准备代理。

后台准备复用已绑定的健康连接，按物理会话识别新连接，即使 endpoint ID 和地址都没变也会重新校验。整组准备成功后，新调用才可选中新连接。准备期间，已准备且健康的连接继续处理请求。如果一条都没有，调用会收到 `Unavailable`，不会等待后台准备。已开始的调用和流保留原路由。

准备失败时保留上一次发布的连接组，并回收本轮新取得的绑定。每个契约独立退避，从 250 毫秒开始逐次加倍，最长 30 秒。契约清单不兼容时等待远端清单或就绪连接组变化。其他契约的加入和重试不会提前触发本契约的重试。

应用可随时显式调用 `PrepareAsync` 等待结果或查看错误，无需等待后台退避结束。如果已有准备任务只覆盖了部分目标连接，显式调用会先等待它成功，再补齐本次调用快照中缺少的连接。两段等待共用原截止时间和取消令牌。取消只结束该调用方的等待。`StopAsync` 会取消并等待后台任务退出。

## Retry

Retry 默认关闭，只对标注 `[Idempotent]` 的 Unary 生效。`MaxAttempts` 是总尝试数（含首次），范围 1–10。Streaming 与 OneWay 不 retry；业务拒绝和明确参数错误不应通过换 endpoint 重试。

每次 retry 在本次调用已准备的候选内重新选路，并受原调用 deadline 约束。backoff、jitter 不能突破剩余 deadline。自定义 `ISharpLinkRetryPolicy` 应只根据 `SharpLinkRetryContext` 返回决定，不执行阻塞 I/O。

## Endpoint admission 与 Circuit Breaker

Endpoint admission 在选择之后、建立物理 attempt 前执行，适合 circuit、区域隔离或自定义容量策略。内置 Circuit Breaker 按 endpoint generation 隔离；旧 generation 排空时状态一起退役。

Breaker 仅统计基础设施结果，Closed 达到最小样本且失败率越界后 Open，等待 `BreakDuration` 后进入 HalfOpen，并限制 probe 数。不要把业务 `PermissionDenied`、`InvalidArgument` 等当 endpoint 健康故障。

## 可运行示例

`demo/Resilience` 建立两个真实 TCP Server，要求两个 endpoint Ready，使用 RoundRobin、Idempotent Retry 和 Circuit Breaker，并证明调用到达两个节点。动态 generation、断连、last-good、retry deadline 和 breaker 退役由 IntegrationTests 覆盖。
