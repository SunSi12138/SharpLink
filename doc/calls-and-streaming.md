# 调用、流式与取消

本文先介绍 5.0 候选版的 Node 和 Peer 调用。契约项目用 `SharpLink.Sdk` 重新生成代码，应用引用同批次的 `SharpLink.Core`。4.x 与 5.0 端点分开部署。维护旧版请跳到 [4.x 调用指南](#4x-调用指南)。

## 在 Node 上调用服务

先启动[快速入门服务端](../samples/QuickStart.Server/Program.cs)。下面沿用[客户端项目](../samples/QuickStart.Client/QuickStart.Client.csproj)和[问候契约](../samples/QuickStart.Contracts/GreetingContracts.cs)，把建连和业务调用的取消令牌分开，方便单独取消请求。

```csharp
using QuickStart.Contracts;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Sdk;

[assembly: SharpLinkRpcContracts(typeof(IGreetingService))]

using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await using var node = SharpLinkNode.CreateBuilder()
    .DialTcp("greeting", "127.0.0.1", 50051)
    .AllowAnonymous("greeting")
    .UseLimits(new NodeLimits { CallTimeout = TimeSpan.FromSeconds(5) })
    .Build();
await node.StartAsync(startup.Token);
await using var session = await node.OpenSessionAsync("greeting", startup.Token);

var greetings = session.GetProxy<IGreetingService>();
using var request = new CancellationTokenSource();
var reply = await greetings.GreetAsync(
    new GreetingRequest { Name = "SharpLink" }, request.Token);
Console.WriteLine(reply.Message);
```

`OpenSessionAsync` 打开独立会话。多个调用方需要共用连接时，用 `node.ConnectAsync("greeting", ct)` 复用活跃会话或加入同一次拨号，由共享会话的所有者负责关闭。两种入口都在 `StartAsync` 之后调用。

`GetProxy<T>()` 等价于 `CreateProxy<T>().Service`。默认在需要远端方法时按需绑定。要在启动阶段发现绑定错误，可把上例从创建代理开始的部分换成以下代码。准备超时只约束这次等待，后续 RPC 另计时间。

```csharp
var proxy = session.CreateProxy<IGreetingService>(new RpcProxyOptions
{
    RequireExplicitPreparation = true,
    Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("batch", "morning"))
});
await proxy.PrepareAsync(TimeSpan.FromSeconds(2), startup.Token);
using var request = new CancellationTokenSource();
var reply = await proxy.Service.GreetAsync(
    new GreetingRequest { Name = "SharpLink" }, request.Token);
Console.WriteLine(reply.Message);
```

严格模式下，活跃会话缺少准备结果时调用会报 `NotPrepared`。同一个 `ValueTask` 只等待一次。需要共享结果时，保存业务值，或先调用一次 `.AsTask()` 并共享所得的任务。

## 在原会话上回调

设备拨号连接中心后，中心可以沿同一会话读取设备数据。两个方向各自绑定契约。在双方引用的契约项目中声明读数接口。

```csharp
using SharpLink.Abstractions;
using SharpLink.Sdk;

[RpcContract]
public interface ISensor : IService
{
    IAsyncEnumerable<int> ReadAsync(
        CancellationToken ct, SharpLinkParentDeadline parent = default);
}
```

在设备端，假设本地拨号端点名为 `hub`，`instance` 实现了 `ISensor`。拨号之前先发布服务，注册句柄要覆盖整个回调期。

```csharp
await using var registration = await node.CreateServiceAsync<ISensor>(
    instance, Expose.On("hub"), ct);
await using var session = await node.OpenSessionAsync("hub", ct);
```

在中心端，给接收设备请求的契约方法和实现加上末尾参数 `CancellationToken ct, SharpLinkCallContextValue call = default`。在异步处理方法里，按框架注入的 `SessionId` 找到原连接。即使同一设备连了多次，也能回到原会话。这里的 `node` 是中心节点，查找后仍可能断线。

```csharp
var peer = node.Peers.Sessions.SingleOrDefault(s => s.SessionId == call.SessionId)
    ?? throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "原会话已关闭");
var sensor = peer.GetProxy<ISensor>();
await foreach (var value in sensor.ReadAsync(ct, call.ParentDeadline))
{
    Console.WriteLine(value);
}
```

显式传入 `call.ParentDeadline` 限制子调用用时，单独传 `ct` 传播取消。省略父期限时子调用使用自己的预算。

请求元数据从 `call.Metadata` 读取，子调用需要的条目由出站代理另行设置。要返回元数据，可在单个响应发出前调用 `call.SetResponseHeaders(metadata)`，或在输出流结束前调用 `call.SetResponseTrailers(metadata)`。出站拦截器在调用下游前用 `next.Observe()` 取得观察对象，分别在响应完成或流结束后读取 `ResponseHeaders` 或 `ResponseTrailers`。

## 发送和消费流

| 契约形态 | 调用方如何判断完成 |
| --- | --- |
| Unary | 等待一次结果或错误 |
| ClientStreaming | 传入一个或多个 `IAsyncEnumerable<T>`，等待单个响应。服务可提前返回，剩余输入会被要求停止 |
| ServerStreaming | 用 `await foreach` 读取到正常结束。最后一个值之后仍可能收到错误 |
| Duplex | 传入输入流并持续读取输出。每路输入分别结束，其他方向可以继续 |
| `[Oneway]` | 等待本地请求写出和可选的输入生产结束。需要确认远端处理结果时使用有响应的调用 |

输出流在调用代理方法时开始计时，第一次 `MoveNextAsync` 才启动远端工作。每个结果只能取一次枚举器，每次等上一次读取完成后再读。提前 `break` 时 `await foreach` 会释放枚举器，手动读取要用 `await using`。再次调用代理方法会发起新请求。

接收方按可用容量授予发送额度，暂停读取会限制生产速度。双工调用应及时消费输出，避免两端都在等对方读完。实现异步迭代器时给取消参数加 `[EnumeratorCancellation]`，把令牌传给内部等待和 `.WithCancellation(ct)`。处理方法返回后停止读取请求输入。双输入、双工和反向调用可参考[双向会话测试](../test/SharpLink.IntegrationTests/NodeV5Tests.cs)。

## 取消与超时处理

- 捕获 `OperationCanceledException` 时，检查传入的令牌是否已取消。问候示例中，可在请求进行中从其他任务调用 `request.Cancel()`。
- 用 `catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DeadlineExceeded)` 处理框架超时。节点的 `CallTimeout` 默认 30 秒，也限制流的总时长。按预期耗时配置上限，方法上的 `[Timeout(2)]` 可将更长的上限缩短到两秒。
- 取消是协作式的。处理器、输入生产者和正在解压的提供程序可能还在使用资源。取消回调应尽快返回。收到超时或断线错误后，先核实业务执行结果，再决定能否重发。

详见 [5.0 的截止时间、重试与响应处理](public-rpc-semantics.md)和[协议 v4](protocol-v4.md)。

---

## 4.x 调用指南

以下内容保留旧版客户端、服务端和协议 v3 的用法。5.0 项目请使用上面的 [Node 调用入口](#在-node-上调用服务)。

## 获取代理与首次调用

4.0 的内建客户端默认按需绑定。下面假定已配置客户端、超时策略和生成契约。

```csharp
await client.ConnectAsync(cancellationToken);
var service = client.GetProxy<IMyService>();
var value = await service.GetAsync(id, cancellationToken);
```

`GetProxy<T>()` 相当于 `CreateProxy<T>().Service`。远端调用优先复用可用路由，缺少路由时按需绑定。多个调用可以共享同一次绑定，但各自等待的时间受原调用期限和取消令牌约束。对延迟枚举的输出流，应在首次读取时处理绑定失败。客户端拦截器直接返回本地结果时，不会为该调用启动远端绑定或输入生产者。

| 需求 | 配置方式 |
| --- | --- |
| 要求连接就绪前具备指定契约 | 在 `SharpLinkClientBuilder` 上调用 `RequireContract<T>()`。可选契约使用 `RegisterContract<T>()`。只关闭静态清单的隐式声明可用 `DisableImplicitContractBinding()`，显式声明和按需绑定仍有效。 |
| 主动预热 | 用 `WaitForContractsReadyAsync(contracts, timeout, cancellationToken)` 等待一组契约，或对具体代理调用 `PrepareAsync`。连接就绪不保证每个可选服务都可用。 |
| 在断线重连期间等待替代连接 | 使用 [`RpcProxyOptions.WaitForReconnect`](client-reconnect-policy.md#等待替代连接)，仅适用于自动绑定，默认关闭。 |
| 禁止代理首次调用时补做绑定 | 设置 `RpcProxyOptions.RequireExplicitPreparation = true`。缺少可用路由时远端调用以 `Unavailable` 失败。同一注册和选择模式已共享的准备结果、显式声明仍有效，该注册会从后续隐式声明中排除。 |
| 在多条连接之间选择 | 默认代理固定一条连接。设置 `BalancePreparedEndpoints = true` 时在已准备的连接中选择。自动均衡代理可直接选用新连接的握手授权。若新连接还需绑定，或代理采用显式准备，可再次准备，或启用[后台准备](resilience.md#自动准备新连接)。 |

监听端向拨号端发起调用需要单独配置 [Peer RPC](rfc/4.0/RFC-002-peer-rpc.md)。监听端使用 `EnablePeerRpc()`，拨号端通过服务端包提供的 `AddService<TContract>(instance)` 显式公开回调服务。监听端通过目标 `IPeerSession.GetProxy<TContract>()` 调用。反向服务有独立的身份验证、准入和拦截配置。

## 等待与共享一次调用的结果

普通生成式 RPC 只需等待一次时，优先使用 `ValueTask` 或 `ValueTask<T>`；每次调用返回的 `ValueTask` 只消费一次。只想保留业务值时，保存 `await` 得到的结果即可。若同一次调用要交给多处等待，可以让契约返回 `Task` / `Task<T>`，也可在尚未消费时对该 `ValueTask` 调用一次 `.AsTask()`，再共享转换所得的 `Task`。转换不会再次发起 RPC，但可能产生额外分配。

## 超时、RpcDeadline 与 TimeBudget

Client 不再隐式选择请求超时 fallback。每个 `SharpLinkClientBuilder` 必须在 Build 前显式三选一：`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 明确关闭 Client-wide fallback；保持未指定状态会使 Build 失败。这个 Client-wide fallback 只自动应用于普通 Unary 调用；OneWay、ClientStreaming、ServerStreaming 和 Duplex 不自动继承它。流式和 OneWay 调用可通过方法 `[Timeout]` 或继承父调用期限携带 `TimeBudget`。方法 `[Timeout]` 是方法级策略，会覆盖 Client fallback；例如 Client custom fallback 为 30 秒、方法 `[Timeout(120)]` 时，该方法的本地策略为 120 秒，而不是两者取最小值。无参数 `[Timeout]` 继续表示使用 Client fallback，因此 Client 选择 `DisableRequestTimeout()` 时不能凭空产生一个 fallback。

Runtime 将选中的 `Timeout` 解析为进程本地、基于 monotonic clock 的 `RpcDeadline`。构造 Request 帧时采样剩余 `TimeBudget` 并写入 wire，帧准备完成后在入队前检查原 deadline；SendPump 不会在实际 emission 时重采样或改写 budget。Server 收到后用自己的 monotonic clock 解析新的本地 `RpcDeadline`，不依赖墙钟同步。Client 的原 deadline 独立约束本地等待；到期不等于撤回已入队的 Request，它仍可能到达 Server。详见 [TimeBudget 采样、入队与 emission](public-rpc-semantics.md#14-timebudget-采样入队与-emission)。

子调用继承上游期限时，框架先选择下游方法或客户端的本地超时，再用父调用的剩余 `TimeBudget` 限制等待时间。每次重入都消耗原有预算。到期错误为 `DeadlineExceeded`，调用方显式取消为 `Cancelled`。Client Activity 使用低基数 `rpc.sharplink.lifetime_source` 标识实际 lifetime 来源：`method_timeout`、`client_recommended_timeout`、`client_custom_timeout` 或 `inherited_time_budget`。`demo/Timeout` 和 `demo/Cancel` 展示两种终止路径。

## 显式调用上下文与子调用

无需会话信息的方法不用加参数。需要时，在契约和实现末尾声明 `SharpLinkCallContextValue call = default`，放在已有的 `CancellationToken` 之后。调用方照旧省略，服务端注入 `SessionId`、`Authentication` 和 `Metadata`。跨 `await`、请求队列、helper 或异步释放时，直接传递或保存当前请求的值，不要存在共享服务字段中。

```csharp
// 契约：Lookup 接收本次服务器上下文。Fetch 允许调用方显式传入父期限。
ValueTask<int> Lookup(int id, CancellationToken ct, SharpLinkCallContextValue call = default);
ValueTask<int> Fetch(int id, CancellationToken ct, SharpLinkParentDeadline parent = default);

// Lookup 实现中，downstream 是目标服务代理。
SharpLinkAuthorization.RequireScope(in call, "orders.read");
return downstream.Fetch(id, ct, call.ParentDeadline);
```

- **服务端注入**也可选择 `SharpLinkCallContextSnapshot? context = null`，与值型参数二选一。框架注入的快照用 `context.Call` 投影为值。自行构造的快照仅是数据，`.Call` 得到未绑定的默认值，不能用于鉴权。客户端传入非默认的服务端上下文会在本地被拒绝。
- **出站控制** `SharpLinkParentDeadline parent = default` 用于所有 RPC 形态。如两者都需要，参数顺序为载荷、取消令牌、父期限、服务端注入，缺省项省略。父期限只在客户端使用，服务端收到该参数的默认值。上述两种控制均不进入请求包装、方法 ID 或 wire hash，不能用于区分重载。
- **嵌套调用**中，[Peer 重入调用](peer-rpc.md#让重入调用共享截止时间)默认继承父期限，其他调用需显式传入。框架取本地策略、自动继承和显式传入的期限中最早者。不传递身份、会话、metadata 或取消令牌。取消仍需单独传入。延迟枚举的流在代理调用时确定预算，而非首次枚举时；过期时返回 `DeadlineExceeded`。重试共享原预算。
- **拦截器**通过 `SharpLinkUnaryCallContext.Call` 读取调用事实。服务端的 `RequestId`、`LocalEndPoint` 和 `RemoteEndPoint` 位于外层上下文。可留存值型调用事实，写响应元数据的权限随本次响应结束而失效。自定义时钟等应用引用仍可能影响可回收模块卸载。
- **手写通道**可在 `IRpcContractChannel` 的五种 `Invoke*` 入口传末尾的 `parentDeadline`；既有 `InvokeChildUnaryAsync` 要求完整有效的父值，仍只应用其期限。

## Metadata

### 请求元数据

`RpcProxyOptions.Metadata` 为使用该代理发起的请求提供元数据，业务方法无须增加参数。下面的例子先预热代理。调用代码所在文件需导入 `SharpLink.Abstractions` 和 `SharpLink.Sdk`。

```csharp
var tenantProxy = client.CreateProxy<IMyService>(new RpcProxyOptions
{
    Metadata = new SharpLinkMetadata(
        new System.Collections.Generic.KeyValuePair<string, string>("tenant", "tenant-a"))
});
await tenantProxy.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);
await tenantProxy.Service.GetAsync(id, cancellationToken);
```

同一契约的代理可以共用同一次准备，但每个代理仍分别携带自己的 metadata。

客户端拦截器可用 `next.InvokeAsync(request, metadata)` 替换本次调用的元数据，传 `null` 清空，省略第二个参数则保留原值。需要追加时，先复制 `context.Call.Metadata` 的条目再构造新集合。该重载只适用于出站调用。服务端从注入参数或拦截器的 `context.Call.Metadata` 读取。元数据受 `MaxMetadataBytes` 限制，避免记录凭据或把任意条目转换为指标标签。

### 响应元数据

在服务方法中使用注入的 `SharpLinkCallContextValue` 写响应。自行创建的快照或由快照投影的 `.Call` 没有响应写入权限。

| 调用形态 | 服务端写入 | 客户端读取 |
| --- | --- | --- |
| Unary、空确认 ACK、ClientStreaming | 发送响应前调用 `call.SetResponseHeaders(metadata)` | 等待下游完成后读 `observation.ResponseHeaders` |
| ServerStreaming、Duplex | 输出流结束前调用 `call.SetResponseTrailers(metadata)` | 将输出流消费至结束后读 `observation.ResponseTrailers` |
| OneWay | 没有响应 | 两个属性均无值 |

客户端在调用下游前用 `var observation = next.Observe();` 获取可留存的观察对象。输出流的 `next` 返回可枚举对象，此时还不能判断是否收到尾部元数据。没有收到相应元数据时属性为 `null`。示例见[拦截器与观测](observability.md#client-interceptor)和[响应元数据集成用例](../test/SharpLink.IntegrationTests/ResponseMetadataIntegrationTests.cs)。

每次响应最多写入一份非空元数据。空集合不占用线字节，超过 `MaxMetadataBytes` 会触发 `ResourceExhausted`。形态不匹配、重复写入或在响应关闭后写入会抛出 `InvalidOperationException`。帧布局见[协议 v3](protocol-v3.md)。

元数据大小按编码后的字节数计算，包含条目数、键值长度和 UTF-8 内容，外层 4 字节长度前缀另计。接收端也会执行本地上限检查，即使没有安装观察器，读到超限元数据仍会以 `ProtocolViolation` 断开连接。下面的服务端方法在输出流正常结束前写入一条尾部元数据。

```csharp
public async IAsyncEnumerable<int> DownloadAsync(SharpLinkCallContextValue call = default)
{
    yield return 11;
    await Task.Yield();
    yield return 22;
    call.SetResponseTrailers(new SharpLinkMetadata(
        new KeyValuePair<string, string>("status", "done")));
}
```

带有错误的响应或流结束帧也可携带元数据。处理异常时可从本次调用的观察对象读取已收到的响应头或尾部。调用被本地取消或连接提前关闭时，可能收不到结束帧。

## Streaming

流式 item 逐项编码，受 stream 和 connection 两级字节窗口约束。消费者只有实际取走 item 后才归还 credit；慢消费者因此限制发送方，而不是无限缓冲。每个接收 dispatcher 最多缓存 4096 个元素，此外仍受字节窗口和 frame 上限约束。

普通生成式输出流已交付的 `byte[]` 等业务值由调用方持有，不是接收缓冲区的借用视图。已取到的 `byte[]` 可以在读取下一项或关闭枚举器后继续使用；如果应用把它留在自己的集合里，这部分内存不由流的 credit 限制。

提前停止消费时必须释放异步枚举器。Client 会发送 `ConsumerAbandoned` Cancel，关闭本地 stream、归还已消费 credit，并抑制迟到响应。不要把返回的 `IAsyncEnumerable<T>` 交给多个并发消费者；框架只支持单消费者。

静态代理的每个 ServerStreaming 或 Duplex 调用结果只能取得一次枚举器，即使第一次没有开始读取。要重新发起 RPC，请再次调用代理方法，而不是重新枚举旧结果。获取枚举器本身不会发送请求；第一次读取才启动调用。

## ClientStreaming 与 Duplex

发送初始 Request 后，ClientStreaming 和 Duplex 可以在流控额度内开始发送输入，不等服务端确认。服务端仍然独立执行准入；如果拒绝调用，客户端会停止生产，服务端会丢弃未交付的输入并归还额度。

原待完成请求决定能否启动生产者；取消或 deadline 已结束的请求不会启动。带 deadline 时，本地等待 Request 发出也使用原预算。

处理器可以不读完输入就返回。调用结束时框架会释放剩余输入并归还额度；不要在处理器返回后继续读它的输入流。

多个输入共享调用的取消令牌。某个输入的异常先结束调用时，客户端先标记其余输入已取消，并向调用方保留原异常。若该输入的错误结束帧已入队，客户端等它实际写出后再发送整次调用的 `Cancel`。队列放不下错误帧时，仍会使用控制帧预留容量发送 `Cancel`。服务端收到取消后会停止为新输出分配流控额度，即使应用的取消回调仍在执行。

同一会话中，等待写出输入错误帧和等待取消帧入队的操作合计受 `MaxPendingRequestsPerConnection` 限制。每个阶段分别最多等待 30 秒。超限或超时会关闭该会话，避免对端一直占用调用名额。

请求和流使用同一物理连接。重连不会迁移已开始的流，Streaming 和 OneWay 也不自动重试。

## OneWay

普通、无 deadline 的非 streaming OneWay 成功只表示 Request 已被本地 SendPump 接收/入队；带 deadline 的 OneWay 还在原预算内等待本地 emission/flush。带输入流的 OneWay 在达到同样的本地发送边界且未取消时即可开始生产，成功还需完成本地生产者生命周期。这些成功都不证明 Server 已收到、admission 已接受或业务已完成；到期也不会撤回已入队字节。

多输入 OneWay 中，某个输入生产失败会通知其余输入停止，写入器退出时按各流的发送顺序补齐结束帧。业务代码应及时响应取消并退出枚举。

服务端接入控制默认不排队 OneWay；超限时丢弃并记录指标。只有明确设置 `QueueOneWayCalls` 才允许等待。业务失败只能通过服务端日志、Activity、指标或应用补偿观察；需要远端结果确认时使用有响应的 RPC。

## `[NonCancellable]`

没有 `CancellationToken` 的 RPC 必须显式标注 `[NonCancellable]`。调用方取消后不再等待并清理框架资源，但服务实现可能继续运行；适用于确实不可取消、可接受后台完成的短任务。长任务应接收 token 并及时观察。

完整调用形态见 `demo/Streaming`、`demo/Oneway`、`demo/Cancel` 和 `demo/Timeout`。

## 4.0 扩展边界

普通业务使用生成的服务代理。生成器专用的 `IRpcContractChannel`、请求流 writer、服务端 bridge 和清单描述符在 `SharpLink.Abstractions.Generated` 中。4.0 使用 Generated API 6 和 [Protocol v3](protocol-v3.md)。升级时用匹配版本重新生成并编译契约、代理、服务与插件。进程内 ABI 校验、连接版本协商和方法签名检查各有独立作用，详见 [4.0 迁移决策](rfc/4.0/RFC-005-v4-breaking-cleanup-and-architecture-refactor.md)。

历史资料包括 [3.0 Codec/API 迁移](unsafe-blit-3.0-migration.md) 和 [早期迁移记录](migration.md)。
