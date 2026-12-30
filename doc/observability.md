# 拦截器与可观测性

SharpLink 4.0 在客户端和服务端共用 `ISharpLinkInterceptor` 与 `AddInterceptor`。每个实例有自己的有序注册表。公开名称、历史迁移与验证范围见[可观测性合同台账](observability-contract-ledger.md)。

## Client Interceptor

客户端在创建逻辑调用时捕获拦截配置。重试发生在整次调用的拦截器内层，不会为每次物理尝试重新进入外层链。本地短路可以直接返回同类型结果，不会启动此次远端绑定或输入生产者。进入远端路径后，默认代理会按需绑定。设置 `RequireExplicitPreparation` 的代理缺少可用路由时返回 `Unavailable`。详见[首次调用](calls-and-streaming.md#获取代理与首次调用)。

通过 `context.Call.Metadata` 读取请求元数据。`next.InvokeAsync(request)` 保留原值，出站调用还可用第二个参数替换或清空元数据。下例在普通标量调用中观察下游结果，只记录状态和响应头数量。

```csharp
using SharpLink.Abstractions;

clientBuilder.AddInterceptor(new ObserveCall());

public sealed class ObserveCall : ISharpLinkInterceptor
{
    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
    {
        var observation = next.Observe();
        try
        {
            return await next.InvokeAsync(request);
        }
        finally
        {
            Console.WriteLine($"{observation.Status} headers={observation.ResponseHeaders?.Count ?? 0}");
        }
    }
}
```

在调用 `next.InvokeAsync` **之前**取得 `next.Observe()`。同一链的阶段共享一个可保留的 `SharpLinkInvocationObservation`，首次请求观察时才分配。它记录 `Status`、`ErrorCode`、`Exception` 和从首次请求观察起算的 `Elapsed`。调用方取消等待时，物理执行可能还在退出。输出流返回可枚举对象时，远端调用可能尚未启动，后续消费仍可能失败。要读取 `ResponseTrailers`，应保留观察对象直到[输出流消费结束](calls-and-streaming.md#响应元数据)。

## Server Interceptor

服务端在准入后的调用准备阶段捕获配置。可从 `context.Method` 取方法，从 `context.Call` 取会话、认证和请求元数据，从 `context.RequestId`、`context.LocalEndPoint`、`context.RemoteEndPoint` 取请求和传输信息。鉴权失败时可抛出对端可见的 `SharpLinkException`。需要短路时返回符合方法形态和可空性约束的结果。服务端不能通过 `next` 替换入站请求元数据。

监听端发起 Peer RPC 回调时，用 `serverBuilder.AddPeerInterceptor(interceptor)` 在反向客户端观察响应头和流尾部元数据。拨号端用服务端包提供的 `clientBuilder.AddPeerInterceptor(interceptor)` 配置反向服务拦截。两端的反向注册与正向管道相互独立。

## 全局强类型拦截器

两端都用 `AddInterceptor(instance)` 注册包围调用的 `InvokeAsync`。只做同步转换时用 `SharpLinkInterceptorRegistration` 选择阶段。以下示例只转换确切的 `string`，其余类型直接通过。

```csharp
using SharpLink.Abstractions;

var trim = SharpLinkInterceptorRegistration.Request<string?>(static (text, _) => text?.Trim());
var trimReply = SharpLinkInterceptorRegistration.Response<string?>(static (text, _) => text?.Trim());
clientBuilder.AddInterceptor(trim).AddInterceptor(new ObserveCall()).AddInterceptor(trimReply);
serverBuilder.AddInterceptor(trimReply);
```

需要覆盖所有请求或响应类型时，在 `ISharpLinkInterceptor` 上实现 `OnRequest<TRequest>` 或 `OnResponse<TResponse>`，再用 `Request(instance)` 或 `Response(instance)` 注册对应阶段。直接传入实例只注册 `InvokeAsync`。未重写的接口方法默认透传。

请求 hook 同步返回原请求或同类型替换，框架自动继续。响应 hook 只处理下游正常返回的业务结果，自动返回原值或同类型替换；
不接收错误、已取消或超过期限的结果，也不接收 ACK 或 OneWay 的完成信号。混合注册时按注册顺序进入、逆序返回。已进入的外层
响应 hook 可以处理成功的本地短路结果；短路之后的内层不会进入。

只有包围调用的 `InvokeAsync` 才接收 `next`。本阶段结束前最多调用一次 `next.InvokeAsync`，并返回或等待其结果。
不要在阶段完成后保存或再次使用 `next`。替换 payload 不会改写原方法、metadata、取消令牌或期限。鉴权和审计也按注册位置进入同一条链，需要覆盖所有短路时请先注册。

单个非流业务参数保留原类型。多个非流业务参数由声明 RPC 的 Contract 程序集生成请求值；Client 和 Server 接收同一个公开只读 struct。
例如 ICalculator.AddAsync(int x, int y, CancellationToken ct) 的包装是 ICalculator_AddAsync_Int32_Int32，成员是 X、Y。
同样规则用于非重载方法；命名可能冲突的自定义或复杂类型从一开始就使用完整签名的稳定后缀，增加重载或调整声明顺序不改已有名称。
如果可读名称已被本 Contract 程序集的现有类型或命名空间占用，生成器保留现有声明，给包装名加稳定后缀。
只差 CancellationToken 或服务器注入上下文、却使用同一 wire 签名的重载无法派发，生成器会报错。

### 多个方法共用同一个请求类型

需要让一个请求 hook 以同一类型处理多个 RPC 时，在声明的方法上显式选用同一个公开 readonly struct：

~~~csharp
using SharpLink.Sdk;

public readonly record struct Operands(int X, int Y);

[RpcContract]
public interface IArithmetic : IService
{
    [RpcRequest(typeof(Operands))]
    ValueTask<int> AddAsync(int x, int y, CancellationToken ct);

    [RpcRequest(typeof(Operands))]
    ValueTask<int> MultiplyAsync(int x, int y, CancellationToken ct);
}
~~~

生成器用不区分大小写的名称一一绑定业务参数与公开可读成员，并校验类型和唯一的公开构造器。
每端只在当前调用有匹配的整次拦截器时构造该类型；仅有逐消息 hook 不会触发显式请求构造。
RPC 签名、编解码顺序及方法标识不变；不标注的方法不会按共有形状自动合并。可取消令牌与调用上下文始终独立传递。
要读写值类型，先检查 typeof(TRequest) == typeof(Operands)，再在匹配分支将其按精确类型解释；
不要把泛型值转换为 object。

升级到 4.0 时使用匹配的生成器重新生成契约、代理和服务端 Stub。共享请求类型由声明契约的程序集提供，消费者直接引用。请求投影只影响本地调用，线上的编码仍按原业务参数进行。

### 只匹配某个类型，或在运行时调整链

`Request<TRequest>` 和 `Response<TResponse>` 仅匹配相同 CLR 类型。
`AroundRequest<TRequest>`、`AroundResponse<TResponse>` 和 `Around<TRequest,TResponse>`
分别固定请求、响应或两者。注册仍是全局的：所有使用 `Operands` 的生成方法都复用同一项。

~~~csharp
using SharpLink.Abstractions.Capabilities;

var transform = SharpLinkInterceptorRegistration.Request<Operands>(
    static (request, _) => request with { X = Math.Max(0, request.X) });
serverBuilder.AddInterceptor(transform);

if (client is ISharpLinkTypedInterceptorRegistryProvider { TypedInterceptors: var registry })
{
    var id = registry.Add(transform);
    registry.SetEnabled(id, false);
    registry.SetEnabled(id, true);
}
~~~

`Move`、`Replace(id, …)`、`Remove` 按注册 ID 操作，同一个定义可有多个 ID。
`GetSnapshot()` 返回包括已停用项的只读顺序；`Replace(registrations)`、`Clear()` 替换整链。
每端只为一次 RPC 捕获一次快照。已捕获快照的调用和同一流后续消息继续使用旧链。
`TryReplaceInterceptors` 也会替换这份注册表中的全部项，包括同步转换和逐消息注册。只想插入一项时请用 `Add`，详见[运行时替换](runtime-interceptors.md)。

### 流式调用：区分整次调用与每条消息

- 整次调用的请求值包含非流业务参数。请求流仍由原来的 producer 和 transport 持有。
- Client Streaming 的结果是服务方法返回的值。Server Streaming 与 Duplex 的整次结果是 `IAsyncEnumerable<T>`，
  可包装或替换；这一步不代表消息已发完。Client 上调用 `next` 得到未枚举的下游结果；替换它不会启动无人消费的远端流。
- 客户端拦截器替换静态契约的输出流后，只要调用尚未取消或超时，读完或提前退出时就会同步调用 `DisposeAsync`。
  请让它尽快返回 `ValueTask`。调用期限和取消令牌可以结束后续等待，无法中断返回前的同步代码。动态模块会保留到实际释放完成。
- `RequestMessages` 和 `ResponseMessages` 分别注册请求项和响应项转换，可以开放泛型，也可以只匹配一个确切项类型。
  前者按注册顺序，后者按逆序。它们不取得 `next`，只在原 producer 或 consumer 取到该项时运行，不单独缓冲。
  逐消息 hook 仍受调用的期限和取消约束，但不会对已受理的流重新做认证；过期凭据仍无法发起新调用。
- ACK 和 OneWay 不进入整次响应 hook；around 拿到的是 `SharpLinkNoResponse` 完成标记。OneWay 仍仅等待本地完成，
  有流输入时可改写请求项，不会增加远端确认。

例如只转换输入流中的负整数，普通标量请求不受这条注册影响。

```csharp
serverBuilder.AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(
    static (item, _) => Math.Max(0, item)));
```

## 业务异常

默认 mapper 将普通未知服务异常映射为 `Internal` 和安全消息。显式抛出的 `SharpLinkException`，以及自定义 `IRpcExceptionMapper` 返回的错误，可能带应用提供的对端可见消息；应用负责确保它能公开。Mapper 本身抛错时，对端退回安全 `Internal`。

Mapper 只存在于 Server invocation layer。生成代码通过每连接的窄 bridge 提交流式终态；
`RpcSession` 只编码已经结构化的错误，不持有 mapper，也不解释 service/contract/method policy。

`EnableDetailedErrors()` 只让内置 mapper 在普通异常响应中使用原异常消息，仅用于可信开发环境。它不控制日志或 Activity；详见 [安全边界](security.md#对端可见的错误)。

## 公开观测合同

4.0 的 [Meter 与 Activity 声明](../src/SharpLink.Abstractions/SharpLinkTelemetry.cs)、[日志编号](../src/SharpLink.Abstractions/LogEvents.cs) 和 [Client support snapshot](../src/SharpLink.Client/SharpLinkClientSupportSnapshot.cs) 是当前入口。拦截器中的观察对象按需创建，不依赖 Activity 采样。绑定、准备、物理尝试与逻辑调用各有不同边界。

以下保留 2.0.3 到 3.0 的历史对照。

| 信号 | 从正式 2.0.3 到 3.0 的声明核对 |
| --- | --- |
| Meter | `SharpLink`，52 个 instrument 的名称、类型和单位保持相同。完整清单见 [3.0 声明](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/src/SharpLink.Abstractions/SharpLinkTelemetry.cs#L15-L142) 与 [2.0.3 声明](https://github.com/SunSi12138/SharpLink/blob/4f9295ffb37ce68985051c11bfd9afc0e23166f3/src/SharpLink.Abstractions/SharpLinkTelemetry.cs)。 |
| Activity | `SharpLink.Client`、`SharpLink.Server` 两个 source；`sharplink.rpc` 是逻辑调用，`sharplink.rpc.attempt` 是 Client Retry 的子 activity。名称未变，不表示每次调用都会创建 span。 |
| ILogger | [31 个 EventId](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/src/SharpLink.Abstractions/LogEvents.cs) 的声明与 2.0.3 相同。级别和字段以实际发射点为准，不从编号区间或常量名推断。例如 Client 1201 当前是 `Information`，Server 的 2101 dispatch failure 是 `Error`。 |
| 错误和诊断 | [结构化错误](error-details.md) 定义 `Code` / `DetailCode`，不要解析 `Message`。[Client support snapshot](troubleshooting.md#导出-client-support-snapshot) 是有界、默认脱敏的时点诊断，不是事件历史；JSON schema 为 [v2](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/src/SharpLink.Client/SharpLinkClientSupportSnapshot.cs#L142-L154)。 |

这张表确认声明，不代表 2.0.3 与 3.0 的每个发射点、标签和计数边界都相同。

### 各信号分别统计什么

- `sharplink.calls.completed` 只计成功；`sharplink.calls.failed` 计失败（含取消）。两者按端观测，不能把 Client/Server 相加当成唯一业务请求数。已经准备代理但没有执行逻辑调用，不计作 RPC。
- 调用开始、成功、失败及计时的稳定维度含 `rpc.side`、数字 `rpc.sharplink.contract_id` 与 `rpc.sharplink.method_id`；失败计数和耗时另有 `rpc.sharplink.status`。`sharplink.calls.duration` 是逻辑调用毫秒，`sharplink.admission.queue.duration` 是排队秒；`sharplink.client.multicluster.mutation.duration` 也是毫秒，但测的是控制面操作。
- 启用 Retry 时，`sharplink.client.attempts` 在每轮尝试开始时记录，早于端点选取、准入和发送；被拒且没有写出 Request 的一轮仍可能计入。`sharplink.client.retries` 记录继续重试的决定，不是下一轮已经开始或已发送的凭证。OneWay 的 Client 本地完成不是对端业务成功，也不增加远端确认。
- `sharplink.streams.active` 表示活动流计数，`sharplink.transport.bytes.*` 是传输字节，两者都不是业务 item 成功数。提前放弃 Client 输出枚举属于取消，不报告正常流完成。逻辑终态也不表示所有传输资源已排空。

### 已有验证和覆盖边界

4.0 的相关用例见[双端逻辑调用](../test/SharpLink.IntegrationTests/TelemetryIntegrationTests.cs)、[混合拦截顺序](../test/SharpLink.IntegrationTests/GlobalUnaryInterceptorTests.Hooks.cs)和[响应元数据](../test/SharpLink.IntegrationTests/ResponseMetadataIntegrationTests.cs)。以下链接记录历史验证范围。

[集成测试](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/test/SharpLink.IntegrationTests/TelemetryIntegrationTests.cs) 覆盖真实 listener、两端逻辑调用、准备阶段不计业务调用、早退取消及部分终态顺序；[detail policy 测试](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/test/SharpLink.UnitTests/Telemetry/SharpLinkRuntimeTelemetryDetailPolicyTests.cs) 覆盖代次、Retry 与服务端请求标签切换。[指标测试](https://github.com/SunSi12138/SharpLink/blob/08be06a537c4d8400bde30e1edec1051d4fb1ae3/test/SharpLink.UnitTests/Abstractions/SharpLinkTelemetryTests.cs) 覆盖部分 topology、admission、共享内存与控制面 tag。

另有实际单一采样器返回 `None` 的隔离 demo，以及 OneWay 客户端本地完成、服务端后续失败的对照；证据及剩余边界见[合同台账](observability-contract-ledger.md#验证收据与仍开放项)。上述定向验证不替代冻结候选的完整场景、平台与基数矩阵。

## Activity

ActivitySource：

- `SharpLink.Client`
- `SharpLink.Server`

逻辑调用可生成 `sharplink.rpc` activity；在 `Detailed` 模式下，每轮 Retry 尝试可另生成 `sharplink.rpc.attempt`。子 activity 的尝试边界可以早于发送；即使出现子 activity，也不表示已经写出 Request，不会重复计作逻辑调用。是否生成仍由采样决定。不要把完整 endpoint、用户 id 或异常文本变成高基数指标标签。

配置 listener 只是允许 source 咨询采样，不保证创建 Activity。实际创建且 `IsAllDataRequested` 为 true 时才附加逻辑调用身份标签和 attempt 的诊断标签；仅用于传播的 Activity 不等于全量采样，不能假设完整标签。应用仍负责采样与导出。

### Runtime telemetry detail

Client 和 Server 都可以通过 `UpdateTelemetryDetailPolicy(mode)` 原子发布 SharpLink 自己拥有的可选 trace detail；根据结果的 `Succeeded` 或 `FailureCode` 处理发布结果。默认 `Detailed` 保持历史行为；`Basic` 保留逻辑调用 activity、稳定 RPC identity 和全部核心 metrics，但省略现有的诊断性 detail，例如 Server request id、Client lifetime-source enrichment 和 retry-attempt 子 activity。

引入 `SharpLink.Abstractions.Capabilities` 后，用 `endpoint is ISharpLinkTelemetryDetailControl telemetry` 检查端点能力。支持时可调用 `telemetry.GetTelemetryDetailPolicySnapshot()` 读取当前代次和模式。未实现该能力的 Client 或 Server 没有可读快照，合法的 `UpdateTelemetryDetailPolicy(mode)` 返回 `UnsupportedByImplementation`，无效的模式仍抛出参数异常。参见[运行时控制面结果](control-plane-results.md#live-telemetry-detail-policy)。

Client 在逻辑调用创建边界捕获一次 detail generation，因此 interceptor suspension、延迟开始的流式枚举和 retry attempts 不会在同一 logical RPC 中混用不同 generation。Server 在 call telemetry 启动边界捕获当前 generation。更新只影响后续调用和事件。

这套 API **不**替代 OpenTelemetry 配置。采样率/`Sampler`、exporter、processor/provider、resource、listener 生命周期仍由应用的 OpenTelemetry / Hosting 配置负责；SharpLink 不动态替换或重命名 `ActivitySource`、`Meter` 或 metric instrument。当前代码没有 SharpLink 自有的可选 `ActivityEvent` 发射点，因此 detail policy 不人为创建新的事件流。

## Meter

Meter 名为 `SharpLink`。核心指标覆盖 calls、duration、pending requests、active streams、connections、bytes、send queue、protocol/auth failures、admission、resolver、retry、breaker 和 shared-memory 路径。

Push instrument 只在对应测量启用时向订阅者报告，不回放过去的测量；为某个 instrument 订阅也不等于全部 instrument 已开启。五个 `ObservableUpDownCounter<long>` 的 Client endpoint/connection 当前值仍会随实际生命周期更新，首次或迟到订阅也可在轮询时读取当前值。这五项无标签，和带 `rpc.side` 的 push `sharplink.connections.active` 不是同一数据，不应该加总或互换。 逻辑调用耗时只在调用开始时测量已启用才采集起点，完成时也要仍启用才能报告；不要把运行中切换订阅当成回补已错过的测量。

部署时通过 OpenTelemetry .NET MeterProvider 订阅 `SharpLink`，通过 TracerProvider 订阅两个 ActivitySource。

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
