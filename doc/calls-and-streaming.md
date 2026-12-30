# 调用、流式与取消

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

Client 不再隐式选择请求超时 fallback。每个 `SharpLinkClientBuilder` 必须在 Build 前显式三选一：`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 明确关闭 Client-wide fallback；保持未指定状态会使 Build 失败。这个 Client-wide fallback 只自动应用于普通 Unary 调用；OneWay、ClientStreaming、ServerStreaming 和 Duplex 不自动继承它。流式/OneWay 调用若要携带本地 `TimeBudget`，应使用方法 `[Timeout]`，或显式传入父调用期限。方法 `[Timeout]` 是方法级策略，会覆盖 Client fallback；例如 Client custom fallback 为 30 秒、方法 `[Timeout(120)]` 时，该方法的本地策略为 120 秒，而不是两者取最小值。无参数 `[Timeout]` 继续表示使用 Client fallback，因此 Client 选择 `DisableRequestTimeout()` 时不能凭空产生一个 fallback。

Runtime 将选中的 `Timeout` 解析为进程本地、基于 monotonic clock 的 `RpcDeadline`。构造 Request 帧时采样剩余 `TimeBudget` 并写入 wire，帧准备完成后在入队前检查原 deadline；SendPump 不会在实际 emission 时重采样或改写 budget。Server 收到后用自己的 monotonic clock 解析新的本地 `RpcDeadline`，不依赖墙钟同步。Client 的原 deadline 独立约束本地等待；到期不等于撤回已入队的 Request，它仍可能到达 Server。详见 [TimeBudget 采样、入队与 emission](public-rpc-semantics.md#14-timebudget-采样入队与-emission)。

当服务处理一个已有上游 `TimeBudget` 的 RPC 并显式传递父期限发起下游 RPC 时，上游剩余 lifetime 是真正的上限：先选择下游方法/Client 的本地 timeout policy，再用父调用的剩余 `TimeBudget` 做 cap。中间 hop 不会重启原始 timeout。到期错误为 `DeadlineExceeded`，调用方显式取消为 `Cancelled`。Client Activity 使用低基数 `rpc.sharplink.lifetime_source` 标识实际 lifetime 来源：`method_timeout`、`client_recommended_timeout`、`client_custom_timeout` 或 `inherited_time_budget`。`demo/Timeout` 和 `demo/Cancel` 展示两种终止路径。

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
- **嵌套调用**不传父期限即独立调用。显式传递时，框架取本地策略和剩余父期限中更早者。不传递身份、会话、metadata 或取消令牌。取消仍需单独传入。延迟枚举的流在代理调用时确定预算，而非首次枚举时；过期时返回 `DeadlineExceeded`。重试共享原预算。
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
