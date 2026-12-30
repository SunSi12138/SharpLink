# 客户端重连策略

SharpLink 由拨号端维护物理连接。掉线后，重连策略控制下一次拨号等待多久。它不会重新提交已失败的 RPC，也不改变动态解析器的监听或重试频率。需要为幂等请求配置重试时，见[服务发现与韧性](resilience.md#retry)。

<a id="current-state--compatibility-matrix"></a>

## 默认重连间隔

每次连续失败后，客户端将基础延迟乘以 `BackoffMultiplier`，截断到 `MaxBackoff`，再应用随机抖动。以下是未调用 `UseReconnectPolicy` 时的默认值。

| 拓扑 | 初始基础延迟 | 倍率 | 基础延迟上限 | 抖动因子 | 连续就绪多久后重置 |
| --- | --- | --- | --- | --- | --- |
| 固定传输或单个静态端点 | 100 毫秒 | 2 | 5 秒 | 0.8 至 1.2 | 30 秒 |
| 多端点静态集群 | 100 毫秒 | 2 | 5 秒 | 1 至 1.25 | 重连成功即重置 |
| 动态解析器集群 | 100 毫秒 | 2 | 5 秒 | 1 至 1.25 | 重连成功即重置 |

基础延迟达到 5 秒后，固定拓扑的一次等待约为 4 至 6 秒，静态和动态集群约为 5 至 6.25 秒。实际恢复时间还要计入任务调度、传输建连、认证和 [Protocol v3 握手](protocol-v3.md)。`MaxBackoff` 不限制这些步骤的耗时。

固定拓扑由客户端维护重连循环。静态集群按端点分别调度。动态集群还区分端点版本，即使新旧端点使用相同的 ID，旧版本已启动的拨号也不能把连接发布给新版本。删除或替换端点后，旧计时器可能等到原延迟到期、策略更新或客户端停止才退出，期间不会再为旧版本发起拨号。

## 等待替代连接

默认代理找不到可用连接时立即返回 `Unavailable`。4.1 起，可以为允许短暂等待的代理或手写契约通道启用 `WaitForReconnect`。下面假设生成的 `IOrders` 包含 `GetAsync`，`orderId` 和取消令牌 `ct` 由应用提供。

```csharp
using SharpLink.Abstractions;
using SharpLink.Client;

await using var client = SharpLinkClientBuilder.Create()
    .UseTcp("127.0.0.1", 7400)
    .UseRequestTimeout(TimeSpan.FromSeconds(3))
    .RequireContract<IOrders>()
    .Build();

await client.ConnectAsync(ct);
var orders = client.CreateProxy<IOrders>(
    new RpcProxyOptions { WaitForReconnect = true }).Service;
var order = await orders.GetAsync(orderId, ct);
```

`RequireContract` 让每条新连接在进入 Ready 集合前取得订单服务路由。握手空间不足时，客户端先发完必需的 Bind。若改用未声明契约，并发首调仍可共享一次按需绑定。启用 `BalancePreparedEndpoints` 时也可以等待重连。按需绑定的均衡代理可以直接选用扩容连接上的订单服务授权。若还需要在后台绑定未声明契约，可设置 `AutoPrepareNewConnections`。

| 时机 | 行为 |
| --- | --- |
| 首次成功连接之前、解析结果没有活动端点 | 调用返回 `Unavailable`。应用负责首次连接 |
| 旧连接已退出选路，替代连接尚未就绪 | 在自动绑定时等待连接发布。原始调用截止时间覆盖等待和后续调用。没有截止时间时，等连接与准备合用 5 秒预算 |
| 多个调用同时等待 | 取消只退出自身等待，超时返回 `DeadlineExceeded`。等待者与显式准备共享每个客户端 64 个名额，超过上限返回 `ResourceExhausted` |
| 客户端停止 | 等待以 `ConnectionClosed` 结束 |
| 请求已经进入物理发送阶段 | 沿用该连接的完成、取消和错误结果。断线、准入拒绝或服务返回的错误仍可能使调用失败 |

`WaitForReconnect` 只影响自动绑定阶段，和 `RequireExplicitPreparation` 同时启用会抛出 `ArgumentException`。它不会重放已发请求，也不会迁移已打开的流。输出流在首次读取时检查绑定。

[重连集成用例](../test/SharpLink.IntegrationTests/DynamicEndpointIntegrationTests.ReconnectBinding.cs)分两批发起 16 个 `AddAsync` 调用。前 8 个在断线后、重连退避期间发起，后 8 个在替代连接完成握手、尚未进入 Ready 集合时发起。连接就绪后才发送这 16 个请求。若握手已取得契约路由，无需补绑。否则它们共用一次 Bind。

## GoAway 与在途调用

双方协商 `GoAwayRequestBound`（能力位 15）后，`GoAway` 载荷前 8 字节是发送方接受的请求 ID 的无符号上界，零表示未接受请求。并发请求可能乱序到达，因此发送方保留最大值。接收方停止在该连接上发起新调用，按关闭原因结束高于上界的待决请求，继续等待其余请求的实际结果。上界以内的 ID 可能存在空缺，不能据此判定业务已经执行或成功。健康检查不参与这个计数。非零上界须符合本方向请求 ID 奇偶规则，后续上界不得升高。

与未协商该能力的 4.0 对端通信时，最后到达的请求 ID 只作提示。客户端继续排空所有待决请求，避免提前结束已接收的高 ID 调用。

## 配置和更新

在创建客户端时可通过 `builder.UseReconnectPolicy(policy)` 设置初始策略。客户端构建后，可通过 `SharpLink.Abstractions.Capabilities` 中的 `ISharpLinkClientReconnectControl` 更新并读取策略。

```csharp
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;

var policy = new SharpLinkReconnectPolicy(
    initialDelay: TimeSpan.FromMilliseconds(200),
    maxBackoff: TimeSpan.FromSeconds(8),
    backoffMultiplier: 2,
    jitterMinimumFactor: 0.9,
    jitterMaximumFactor: 1.1,
    stableResetWindow: TimeSpan.FromSeconds(20));

if (client is not ISharpLinkClientReconnectControl control)
    throw new NotSupportedException("此客户端未提供运行时重连策略控制。");

var result = control.UpdateReconnectPolicy(policy);
if (!result.Succeeded)
    throw new InvalidOperationException($"重连策略更新失败 {result.FailureCode}");

var current = control.GetReconnectPolicy();
```

初始延迟必须为正，上限不得小于初始延迟。倍率至少为 1。两个抖动因子均须为正，上界不得小于下界。倍率和抖动因子都必须为有限值。将两个因子都设为 1 可关闭抖动。`StableResetWindow` 不能为负，设为零表示重连成功即重置。

多集群客户端的每个子客户端独立维护策略。可以在 `AddCluster(..., child => child.UseReconnectPolicy(policy))` 的子构建器上分别配置。

## 更新对现有重连的影响

- 发布与当前值相同的策略时，已有等待继续计时。
- 发布不同的策略时，正在等待的重连任务会被唤醒，按新策略重新计算一次完整等待。客户端保留当前退避进度，把基础延迟限制在新的 `[InitialDelay, MaxBackoff]` 范围内，并使用新的抖动因子。调低初始值不会把连续失败的进度退回起点，调高上限也不会立即拉长当前基础延迟。
- 已经开始的拨号会继续执行。拨号完成后按最新策略处理结果。更新策略不会并行再发起一次拨号。
- 客户端保留已有的就绪时间记录。下次断线时按当时的 `StableResetWindow` 判断是否已稳定足够久。

## 首次启动与停止

`ConnectAsync` 等待本轮连接结果。`StartAsync` 允许在没有可用连接时完成本地启动，并由后台任务尝试首次连接。首次拨号没有重连延迟。使用后台启动方式时，请先调用 `StartAsync`，再用 `WaitForReadyAsync` 等待至少一条连接可用。在客户端仍处于 `Created` 状态时直接调用 `WaitForReadyAsync` 会抛出 `InvalidOperationException`。取消只结束本次等待。

`StartAsync` 的首次连接任务有一条特殊规则。如果首次连接失败且后台任务正在等待，更新为不同的重连策略会让它立即再试一次。若这次仍然失败，将从新策略的初始延迟开始等待。首次连接成功后，后续掉线遵循上面的拓扑重连规则。

`StopAsync` 会取消并等待重连任务退出。停止后不会再为此客户端拨号。对于[双向 RPC](peer-rpc.md)，监听端持有的反向代理只属于原物理连接。重连后两端重新握手，监听端应重新获取会话和代理。连接池缩容或滚动刷新时的反向排空有独立的 5 秒上限，更新重连策略不会改变这段时间。
