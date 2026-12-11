# 调用、流式与取消

## 等待与共享一次调用的结果

普通生成式 RPC 只需等待一次时，优先使用 `ValueTask` 或 `ValueTask<T>`；每次调用返回的 `ValueTask` 只消费一次。只想保留业务值时，保存 `await` 得到的结果即可。若同一次调用要交给多处等待，可以让契约返回 `Task` / `Task<T>`，也可在尚未消费时对该 `ValueTask` 调用一次 `.AsTask()`，再共享转换所得的 `Task`。转换不会再次发起 RPC，但可能产生额外分配。

## 超时、RpcDeadline 与 TimeBudget

Client 不再隐式选择请求超时 fallback。每个 `SharpClientBuilder` 必须在 Build 前显式三选一：`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 明确关闭 Client-wide fallback；保持未指定状态会使 Build 失败。这个 Client-wide fallback 只自动应用于普通 Unary 调用；OneWay、ClientStreaming、ServerStreaming 和 Duplex 不自动继承它。流式/OneWay 调用若要携带本地 `TimeBudget`，应使用方法 `[Timeout]`，或继承已有父调用 lifetime。方法 `[Timeout]` 是方法级策略，会覆盖 Client fallback；例如 Client custom fallback 为 30 秒、方法 `[Timeout(120)]` 时，该方法的本地策略为 120 秒，而不是两者取最小值。无参数 `[Timeout]` 继续表示使用 Client fallback，因此 Client 选择 `DisableRequestTimeout()` 时不能凭空产生一个 fallback。

Runtime 将选中的 `Timeout` 解析为进程本地、基于 monotonic clock 的 `RpcDeadline`。构造 Request 帧时采样剩余 `TimeBudget` 并写入 wire，帧准备完成后在入队前检查原 deadline；SendPump 不会在实际 emission 时重采样或改写 budget。Server 收到后用自己的 monotonic clock 解析新的本地 `RpcDeadline`，不依赖墙钟同步。Client 的原 deadline 独立约束本地等待；到期不等于撤回已入队的 Request，它仍可能到达 Server。详见 [TimeBudget 采样、入队与 emission](public-rpc-semantics.md#14-timebudget-采样入队与-emission)。

当服务处理一个已有上游 `TimeBudget` 的 RPC 并继续发起下游 RPC 时，上游剩余 lifetime 是真正的上限：先选择下游方法/Client 的本地 timeout policy，再用父调用的剩余 `TimeBudget` 做 cap。中间 hop 不会重启原始 timeout。到期错误为 `DeadlineExceeded`，调用方显式取消为 `Cancelled`。Client Activity 使用低基数 `rpc.sharplink.lifetime_source` 标识实际 lifetime 来源：`method_timeout`、`client_recommended_timeout`、`client_custom_timeout` 或 `inherited_time_budget`。`demo/Timeout` 和 `demo/Cancel` 展示两种终止路径。

## 显式调用上下文与子调用

- **只读取本次请求的信息**：使用 `SharpLinkCallContextValue context = default`。例如
  `ValueTask<int> Lookup(int id, SharpLinkCallContextValue context = default)`，调用方仍写
  `service.Lookup(id)`。服务端从值中读取 `SessionId`、`Authentication` 和 `Metadata`，也可以把它显式交给下层代码，不要求下层读取 `Current`。
- **确实依赖 ambient 上下文**：使用 `SharpLinkCallContextSnapshot? context = null`。它显式要求框架在服务执行时提供快照，并安装调用作用域，使下层能通过 `SharpLinkCallContext.Current` 读取。同一调用里不同时声明两种注入参数。
- **兼容现有 ambient 读取方**：`SharpLinkCallContext.Current` 是只读、可为空的当前执行上下文入口，不是所有服务方法都有的全局状态。没有 ambient 需求的调用可能不安装它；配置、调用路径或既有 middleware 也可能使它存在。显式值不保证 `Current` 一定为空，因此只读取字段的代码应使用收到的值，不要回退到 `Current`。

两种注入参数都只在服务端绑定，不是 wire payload；Client 只能省略参数或传默认占位值，不能伪造服务端身份或 metadata。显式值和普通快照可以跨 `await`、在调用返回后保留；它们不借用活动连接或可复用调用槽。无期限且无 metadata 的调用可能复用同一连接的普通快照，不要以对象引用当作 RPC 标识。

**旧 Server 拦截器例外。** 使用旧 `ISharpLinkServerInterceptor` 时，`Current` 和注入的 `SharpLinkCallContextSnapshot` 可能指向同一个 `SharpLinkServerInvocationContext`。这是调用期间借用的拦截器上下文，不要在对应调用返回后保留，也不要通过转换成基类来延长它的使用期。需要留存信息时，请复制会话标识、鉴权信息和 metadata，或使用显式值。仅启用新的泛型拦截器不会改用这种旧上下文。

作用域退出会恢复此前的 `Current`。若后台工作捕获了 `ExecutionContext`，退出不会撤销已捕获的引用，独立后台工作不应把它当成仍在执行的 RPC。普通快照与显式值不直接持有动态服务、生成的派发对象或模块租约；应用捕获的对象、自定义时钟以及旧调用上下文保留的拦截器链或异常仍可能保留模块引用。保留上下文不保证可回收模块已卸载。

需要从显式值发起子 Unary 时，预先准备目标 `IRpcContractChannel`，并预先绑定目标方法描述和 codecs。
每次调用时传入本次父值，不重新 Prepare：

```csharp
return await childChannel.InvokeChildUnaryAsync(childMethod, request, requestCodec,
    responseCodec, in context, cancellationToken: cancellationToken);
```

此参数只限制该次下游调用的 deadline，不复制身份、会话或 metadata；子调用仍使用目标连接自己的身份和调用自己的 metadata。子调用同时受自身超时策略、显式父调用和当前 ambient 父调用（如有）约束，以最早期限为准。没有 deadline 的有效父值不新增期限；`default` 不是可传给此入口的有效父值，过期父值在发送前返回 `DeadlineExceeded`。自定义 `IRpcContractChannel` 若没有实现该可选入口，默认会抛出 `NotSupportedException`。

需要让普通类型代理和流式调用自动继承父期限时，应使用 `SharpLinkCallContextSnapshot? context = null` 保留 ambient 作用域。仅注入显式值、没有 ambient、也没向子 Unary 传父值时，另一次调用按自身超时策略独立执行。

## Metadata

Metadata 随 RPC 传输，不是业务合同参数。用 `RpcProxyOptions.Metadata` 为使用该代理发起的调用设置 metadata。连接就绪后，先准备代理，再通过 `Service` 发起调用：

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

Client interceptor 仍可通过 `SharpLinkClientInvocationContext.Metadata` 为横切策略补充/变换当前逻辑调用的 metadata；不要用调用顺序或全局可变 interceptor 状态模拟 caller-selected metadata。服务端从显式注入的调用上下文或 Server interceptor context 读取。Metadata 受 `MaxMetadataBytes` 限制，适合低基数路由/诊断信息，不适合大对象、凭据日志或无限增长标签。

## Streaming

流式 item 逐项编码，受 stream 和 connection 两级字节窗口约束。消费者只有实际取走 item 后才归还 credit；慢消费者因此限制发送方，而不是无限缓冲。每个接收 dispatcher 最多缓存 4096 个元素，此外仍受字节窗口和 frame 上限约束。

普通生成式输出流已交付的 `byte[]` 等业务值由调用方持有，不是接收缓冲区的借用视图。已取到的 `byte[]` 可以在读取下一项或关闭枚举器后继续使用；如果应用把它留在自己的集合里，这部分内存不由流的 credit 限制。

提前停止消费时必须释放异步枚举器。Client 会发送 `ConsumerAbandoned` Cancel，关闭本地 stream、归还已消费 credit，并抑制迟到响应。不要把返回的 `IAsyncEnumerable<T>` 交给多个并发消费者；框架只支持单消费者。

静态代理的每个 ServerStreaming 或 Duplex 调用结果只能取得一次枚举器，即使第一次没有开始读取。要重新发起 RPC，请再次调用代理方法，而不是重新枚举旧结果。获取枚举器本身不会发送请求；第一次读取才启动调用。

## ClientStreaming 与 Duplex

发送初始 Request 后，ClientStreaming 和 Duplex 可以在流控额度内开始发送输入，不等服务端确认。服务端仍然独立执行准入；如果拒绝调用，客户端会停止生产，服务端会丢弃未交付的输入并归还额度。

原待完成请求决定能否启动生产者；取消或 deadline 已结束的请求不会启动。带 deadline 时，本地等待 Request 发出也使用原预算。

处理器可以不读完输入就返回。调用结束时框架会释放剩余输入并归还额度；不要在处理器返回后继续读它的输入流。

请求和流使用同一物理连接。重连不会迁移已开始的流，Streaming 和 OneWay 也不自动重试。

## OneWay

普通、无 deadline 的非 streaming OneWay 成功只表示 Request 已被本地 SendPump 接收/入队；带 deadline 的 OneWay 还在原预算内等待本地 emission/flush。带输入流的 OneWay 在达到同样的本地发送边界且未取消时即可开始生产，成功还需完成本地生产者生命周期。这些成功都不证明 Server 已收到、admission 已接受或业务已完成；到期也不会撤回已入队字节。

服务端接入控制默认不排队 OneWay；超限时丢弃并记录指标。只有明确设置 `QueueOneWayCalls` 才允许等待。业务失败只能通过服务端日志、Activity、指标或应用补偿观察；需要远端结果确认时使用有响应的 RPC。

## `[NonCancellable]`

没有 `CancellationToken` 的 RPC 必须显式标注 `[NonCancellable]`。调用方取消后不再等待并清理框架资源，但服务实现可能继续运行；适用于确实不可取消、可接受后台完成的短任务。长任务应接收 token 并及时观察。

完整调用形态见 `demo/Streaming`、`demo/Oneway`、`demo/Cancel` 和 `demo/Timeout`。

## 3.0 扩展边界

业务只通过生成的契约 proxy 调用 Unary、OneWay 和三类 Streaming。Generated API 5
用准备过的 `IRpcContractChannel` 与生成的 client-stream writer / server bridge 连接调用生命周期；
bridge 不公开 Session、dispatcher 或 flow-control mutator。所有框架后台发送/排空仍由 owner
监督并在停止时等待；应用提前停止枚举必须释放 enumerator。调用时间只传播剩余 TimeBudget
（Protocol v2 minor 6），不读取跨机器绝对 deadline。3.0 Codec/API 变化见 [3.0 migration](unsafe-blit-3.0-migration.md)；历史 1.1.1→2.0 迁移见 [migration](migration.md)。
