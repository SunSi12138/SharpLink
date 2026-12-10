# 拦截器与可观测性

## Client Interceptor

`ISharpLinkClientInterceptor` 在逻辑调用层执行，可通过 `SharpLinkClientInvocationContext.Metadata` 添加或替换 envelope metadata、短路调用或观察结果。每个 `next` 只能调用一次；返回前必须等待它完成，不能启动后丢弃 `ValueTask`。

在 #999 的准备式代理上，只返回本地结果的 interceptor 不需要 `PrepareAsync`，也不会连接或启动请求流生产者。一旦走到远端调用的 `next`，只使用该调用创建时已准备的绑定：没有绑定就返回 `Unavailable`，不会在请求里补做准备或自动重试。

旧 object Client interceptor 开启后请求值可能装箱，结果通过 `SharpLinkClientInvocationResult` 表示。短路结果必须与生成签名匹配，否则调用以 `Internal` 失败。零 interceptor 时走不装箱的生成快路径。

## Server Interceptor

Server interceptor 可做授权、审计、租户策略或异常边界。带响应的方法必须调用 `next` 或抛出 `SharpLinkException`；OneWay 可以明确短路。返回时 context 提供最终 `Status`、`ErrorCode`、`Exception` 和 `Elapsed`。

Interceptor 按注册顺序进入、逆序退出。不要在单例 interceptor 中保存某次调用 context；context 生命周期只覆盖调用。

## 生成式 typed Interceptor

需要读取或替换 payload 时，为契约方法添加 `[RpcTypedInterception]`，再用生成绑定配置需要的一端或两端：

```csharp
[RpcContract]
public interface IOrders : IService
{
    [RpcTypedInterception]
    ValueTask<int> QuoteAsync(int quantity, CancellationToken cancellationToken);
}

public sealed class LimitQuantity : ISharpLinkTypedInterceptor<IOrders_QuoteAsyncRequest, int>
{
    public ValueTask<int> InvokeAsync(SharpLinkTypedInvocation<IOrders_QuoteAsyncRequest, int> call,
        SharpLinkTypedNext<IOrders_QuoteAsyncRequest, int> next)
    {
        if (call.Request.quantity <= 0)
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "quantity must be positive");

        return next.InvokeAsync(new IOrders_QuoteAsyncRequest(Math.Min(call.Request.quantity, 100)));
    }
}
```

Client 和 Server 构建后，各自注册同一个生成方法。检查每次发布的 `Succeeded`：

```csharp
var method = IOrdersSharpLinkMethods.QuoteAsync;
var serverUpdate = server.TryReplaceTypedInterceptors(method, [new LimitQuantity()]);
var clientUpdate = client.TryReplaceTypedInterceptors(
    client.GetLocalContract<IOrders>(), method, [new LimitQuantity()]);
```

Client 的本地契约句柄和生成方法绑定必须对应同一个 CLR 契约类型。即使 wire 标识相同，也不能用旧模块
的绑定发布或清除新模块的策略。空序列只移除该注册中该方法的 typed stages；旧授权、审计等 interceptor
始终在外层。旧链拒绝或短路时，不会执行 typed stages；
两种链混用仍有原 object 边界。

### 阶段、结果与流的所有权

序列按注册顺序进入。Client 在逻辑调用创建时捕获链，延迟枚举也沿用它。Server 受理对准确服务注册的
调用时捕获链，早于 DI 激活和旧拦截器；已受理的调用即使尚未进入 typed 链，也沿用当时的 stages。

动态 Server 服务先注册，再用该注册的生成方法配置。热替换不沿用旧代 interceptor 实例：
原来配置过 typed 策略的方法在新代配置前仍先经过旧授权，通过授权后返回 `FailedPrecondition`。
用新代生成方法发布 stages（或显式发布空序列）后才继续。旧代在物理调用排空后只释放自身的 stages，
不影响新代。动态 Client 的逻辑超时可以先返回；模块租约等到
[物理拦截阶段退出](dynamic-modules-and-multicluster.md#assemblyloadcontext-所有权)才释放。

`call.Facts` 可复制保留；`call`、`next` 和 options 只供同一个 stage 使用，允许跨该 stage 自己的 await。
直接返回 `TResult` 可短路；如果调用了 `next.InvokeAsync()`，需 await 或直接返回它的结果，只消费一次。
`next(replacement)` 只替换 payload，不改变调用身份、Deadline 或取消令牌。提前退出且下游仍挂起时，
Client 报错后独立排空原结果，Server 先等待原物理工作排空再结束本次调度。

ACK／OneWay 使用 `SharpLinkTypedNoResult`，不添加 wire payload。流式方法的 typed 请求只包含初始 payload。
输出 `TResult` 为 `IAsyncEnumerable<T>`；可包装后返回，不自行泵送。Client 的原输出直到枚举才启动
dispatcher 和 producer；如果选择另一条流且不枚举原流，就不会启动原传输。credit、输入流和物理回收仍由原 RPC 管理。

### 只读事实和 Client 出站 Metadata

只观察时读 `call.Facts`，无需取 `Request`。Client facts 不代表 Server session 或鉴权身份。
在 Client stage 开始 `next` 之前，可用 `call.TryGetClientOptions(out var options)` 获取出站权限：
不写保留原值，`options.SetMetadata(null)` 清空，传入非空 metadata 替换。已经复制的 facts 保持原值。
Server 的这个入口返回 false。

Server 默认保留 `SharpLinkCallContext.Current`。只有 handler 与 stages 都不依赖 ambient 行为（含间接鉴权和自动继承期限）时，
才选择 `[RpcTypedInterception(SharpLinkTypedContextMode.Explicit)]`。用 `call.Facts.Context` 读取显式事实，
用 `GetRemainingDeadline()` 查预算；发起子调用时[传入父上下文](calls-and-streaming.md#显式调用上下文与子调用)。
显式模式在没有注册 typed stages 时也生效，并保留应用的 ExecutionContext 和 Activity。

## 业务异常

默认未知服务异常映射为 `Internal` 和安全消息。`IRpcExceptionMapper` 可根据 Server context 返回具体 `SharpLinkException`。Mapper 本身抛错不会破坏 session 写路径，框架退回安全 `Internal`。

Mapper 只存在于 Server invocation layer。生成代码通过每连接的窄 bridge 提交流式终态；
`RpcSession` 只编码已经结构化的错误，不持有 mapper，也不解释 service/contract/method policy。

`EnableDetailedErrors` 会把业务异常详情返回给对端，仅用于可信开发环境。

## Activity

ActivitySource：

- `SharpLink.Client`
- `SharpLink.Server`

逻辑调用生成 `sharplink.rpc` activity；retry 的物理 attempt 在 `Detailed` telemetry detail 模式下生成独立 attempt activity，但不会重复逻辑调用计数。稳定基础标签使用 contract/method id、kind 等 RPC identity；不要把完整 endpoint、用户 id 或异常文本变成高基数指标标签。

### Runtime telemetry detail

Client 和 Server 都可以通过 `UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode)` 原子发布 SharpLink 自己拥有的可选 trace detail。默认 `Detailed` 保持历史行为；`Basic` 保留逻辑调用 activity、稳定 RPC identity 和全部核心 metrics，但省略现有的诊断性 detail，例如 Server request id、Client lifetime-source enrichment 和 retry-attempt 子 activity。

Client 在逻辑调用创建边界捕获一次 detail generation，因此 interceptor suspension、延迟开始的流式枚举和 retry attempts 不会在同一 logical RPC 中混用不同 generation。Server 在 call telemetry 启动边界捕获当前 generation。更新只影响后续调用/事件；`GetTelemetryDetailPolicySnapshot()` 可读取当前 generation 和 mode。

这套 API **不**替代 OpenTelemetry 配置。采样率/`Sampler`、exporter、processor/provider、resource、listener 生命周期仍由应用的 OpenTelemetry / Hosting 配置负责；SharpLink 不动态替换或重命名 `ActivitySource`、`Meter` 或 metric instrument。当前代码没有 SharpLink 自有的可选 `ActivityEvent` 发射点，因此 detail policy 不人为创建新的事件流。

## Meter

Meter 名为 `SharpLink`。核心指标覆盖 calls、duration、pending requests、active streams、connections、bytes、send queue、protocol/auth failures、admission、resolver、retry、breaker 和 shared-memory 路径。

指标只有存在 listener 时才执行记录热路径。部署时通过 OpenTelemetry .NET MeterProvider 订阅 `SharpLink`，通过 TracerProvider 订阅两个 ActivitySource。

对于静态 Singleton、无 Server interceptor、带响应的 Unary，如果没有实际创建 Activity 且 Handler 返回的任务尚未成功完成，服务端将 metric scope 交给已有的池化 ServerCallCancellationState；响应派发 continuation 在消费 Handler 结果时完成指标并清除 scope，关闭 Meter 的响应状态机不再包含 scope 字段，而不是额外等待一个 telemetry 异步状态机。终态指标仍先于响应或错误映射，且 Meter 回调的 ExecutionContext 隔离保持不变。Trace、动态服务、流式调用及 Client pending owner 暂时保持原有边界。

Client 的已观测输出流使用一个单次枚举包装对象：ServerStreaming 在同一包装中完成 metric 与逻辑调用所有权，Duplex 仍由外层迭代器释放逻辑调用。消费者提前结束时直接记录 Cancelled 与 consumer_abandoned，不构造仅用于遥测的取消异常；Activity 的状态及 error.type 保持兼容。

### OpenTelemetry 聚合与导出边界

SharpLink 发布的 Meter 仍然只依赖 .NET Metrics API。真实 OpenTelemetry SDK 的聚合
发生在同步 measurement callback 中，首次遇到新标签组合时的 series 初始化、聚合
状态与后续导出不能算成 SharpLink 自身的 push helper 分配。生产环境应保持一个长生命周期
MeterProvider，使用周期性 metric reader 导出；不要在 RPC 内执行 ForceFlush、
创建 provider、同步网络请求或构建 exporter。周期性 reader 也不能保证所有 SDK 内部
同步聚合都零分配。

如果业务只需要客户端/服务端调用总量，可以显式选择低基数 View，例如：

```csharp
using var provider = OpenTelemetry.Sdk.CreateMeterProviderBuilder()
    .AddMeter("SharpLink")
    .AddView("sharplink.calls.started", new MetricStreamConfiguration
    {
        TagKeys = ["rpc.side"],
        CardinalityLimit = 32
    })
    .Build();
```

实际部署还需配置 reader/exporter。这个 View 丢弃 contract/method 维度，不能替代
需要方法级排障的默认完整标签；对 duration 应保留 rpc.sharplink.status。
低基数 View 主要减少 series 的数量和首次初始化成本，不保证降低生产者热路径 CPU。
初次 32 方法对照中，完整标签与 Rollup 均为稳态 0 B/pair，但 Rollup 的记录耗时中位数
约为完整标签的 1.97 倍（首次 series 分配 97,792 B 降至 5,408 B）。因此保留完整标签
作为默认建议；只有确实需要控制基数、且独立实测接受 CPU/维度取舍时才启用 Rollup。
不要为了获得 0 GC 数字而默认丢弃维度或在库内部重写/延迟指标。

`test/SharpLink.Benchmarks` 提供 opt-in SDK 1.21.0 实验入口（普通构建和生产包
不引用 OpenTelemetry）：

```bash
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release -p:SharpLinkOtelEvidence=true
dll=test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll
for mode in off listener full rollup periodic; do
  DOTNET_TieredCompilation=0 dotnet "$dll" --otel-meter-evidence "$mode" 256
done
```

每个模式独立进程。32/256 个预注册方法 ID 的两端 CallScope（一个 pair 对应两次
逻辑调用观测），区分首次 series 录入、稳态记录、独立 SDK collect/export。
full 保留默认完整标签；rollup 只保留 side/status，在四个成功调用 instrument 上
验证聚合值和 series 数。真实 periodic reader 使用一个可阻塞的校验 exporter，
验证 producer 可在 exporter 尚未释放时完成，并等待新序号的周期导出批次验证精确累计计数。
SDK 1.21.0 的并发 Collect/ForceFlush 可能合并到正在结束的旧采集，不能把 Flush 返回
成功本身作为新快照的证明。测试对阻塞前/后批次分别校验计数及序号，限制等待时间，
不允许使用旧快照或放宽计数。
该 exporter 是测试替身，不代表 OTLP 序列化、网络、Collector 或后端的成本。
只有该明确窗口内原始线程字节为 0 才能声称该 producer 负载零分配；另存全进程
分配与独立 collection 成本，不做相减归因。参考
[OTel .NET SDK View 配置](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.21.0/docs/metrics/customizing-the-sdk/README.md)。

### Observable Meter

五个 endpoint/connection 累积 ObservableUpDownCounter 保持原有无标签 long
标量回调。实际 .NET 10.0.15 的 MeterListener 轮询对照中，原实现已在普通、回调重入
和独立线程并发的预热后窗口实现 0 B；自定义复用枚举器未减少分配且增加 CPU 开销，
因此不采用。独立分配门禁核对全部五项的读数、类型、unit、空标签和次数，并保留
并发、重入、异常恢复与延迟订阅的验证。零分配结论仅限实测 runtime 与稳态轮询窗口，
不包括首次初始化、其他 runtime 或 SDK collection/export。

## 日志

`LogEvents` 为 connection、RPC、stream、transport、server、client 分配稳定数字区间。结构化模板字段保持固定；不要把 token、anonymous-pipe handle 或未经清理的 metadata 写入日志。

使用 Microsoft `LoggerFactory` 时，服务端的请求作用域让业务日志继承 `SessionId` 和 `RequestId`。最低日志级别只控制哪些记录被输出，不控制是否采集作用域；即使成功调用没有输出日志，采集作用域仍有开销。

若某个 `LoggerFactory` 下的日志提供程序都不依赖作用域，可为该工厂设置 `LoggerFilterOptions.CaptureScopes = false`。这会关闭该工厂的所有作用域采集，不只影响 SharpLink；需要按会话或请求关联日志时，请保留采集。

`demo/InterceptorsTelemetry` 注册双端 interceptor 和 ActivityListener，并验证两个调用 activity；`demo/Log` 展示 ILogger 集成。
