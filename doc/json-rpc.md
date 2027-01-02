# 用 JSON-RPC 2.0 调用 SharpLink 服务

脚本、浏览器和已有 JSON-RPC 客户端可以通过 `SharpLink.Interop.JsonRpc` 调用 C# 服务。网关在独立入口解析 JSON，按生成的 Schema 转换参数和结果。5.0 Node 原生端口使用 Protocol v4。需要从 .NET 上传流或调用双工流时，请看 [Schema 与 DynamicClient](schema-dynamic-client.md)。

想先跑通请求，可以直接使用 [Python 和 Node.js 报价样例](../samples/JsonRpc.Gateway/README.md)。下文使用其中的 `IQuotes` 契约。

## 选择入口

| 调用场景 | 宿主入口 | 客户端发送的内容 |
| --- | --- | --- |
| 普通调用、通知、批次 | 默认 HTTP POST `/rpc` | 请求体是一个 JSON 对象或非空数组 |
| 还需要取消、上传、输出流、双工或反向请求 | 默认 WebSocket `/rpc/ws` | 每条 WebSocket 文本消息包含一个完整 JSON 值，允许分片 |
| 本地子进程或命令行工具 | `RunStdioAsync` | 双向会话。默认 UTF-8 NDJSON，可显式改用 `Content-Length` 分帧 |

HTTP 的每次 POST 互相隔离。普通请求、通知和批次无需协商。WebSocket 和标准输入输出各自维护会话状态。每个流调用都要用单独的带 ID 请求打开。HTTP、批次项和无 ID 通知均不能开流。WebSocket 仅支持文本帧。

### 上传、命名输入和双工流

通过 WebSocket 或 stdio 先调用 `sharplink.capabilities`，确认返回 `streams/1` 后再使用协商出的窗口、并发上限和单项大小。普通值用 `params`，流描述用 `_meta.streams`。拨号方使用 `d:` 加递增序号，监听方使用 `l:`。输入槽名来自 Schema，输出槽固定为 `$out`。收到 `$/stream/accepted` 后才能按信用额度发送。每槽的首项序号为 0，`complete` 只结束这一个方向，整个请求通过原始 ID 的最终结果或错误结算。

| 调用形态 | `_meta.streams` 中的槽位 | 成功时原 ID 收到的 `result` |
| --- | --- | --- |
| 仅输出 | `inputs: []` 和 `outputCredit` | 输出半关闭后返回 `call` 与输出项总数 `count` |
| 上传后返回普通值 | `inputs` 包含全部输入名，省略 `outputCredit` | 方法返回值 |
| 双工 | `inputs` 包含全部输入名，同时提供 `outputCredit` | 与仅输出相同 |
| 带输入的 OneWay | 用 `sharplink.stream.open` 包装，省略 `outputCredit` | `null` 只表示网关已接收，无法据此推断远端业务结果 |

例如，双工调用 `IMath.Double` 可以在输入 `x` 结束之前收到结果。上传多个输入时，每个名称只出现一次，每个输入槽都独立计数和关闭。带输入的 OneWay 将原方法名和普通参数放进 `"params":{"method":"契约.方法","params":{}}`，描述符仍位于最外层的 `_meta.streams`。网关校验完全部输入槽的 `complete` 后即可返回 `null`，无需等业务处理结束。已接收的输入仍可由处理器读取。后续业务异常不会再向原 ID 发送错误。

[Python 与 Node.js 双向示例](../samples/JsonRpc.Gateway/streams.md)演示在上传结束之前读取首个结果、交叉传送两个输入，以及从网关反向调用。两个程序是 JSON-RPC 客户端，连接网关入口。

## 接入已有宿主

在 ASP.NET Core 项目中使用同一版本的包。契约所在的项目需要 `SharpLink.Sdk`，并为接口添加 `[RpcContract, SharpLinkDiscoverable]`。生成器会在编译时检查类型布局。

```sh
dotnet add package SharpLink.Sdk --version 5.0.0
dotnet add package SharpLink.Core --version 5.0.0
dotnet add package SharpLink.Interop.JsonRpc --version 5.0.0
```

下面的函数使用应用已有的 SharpLink 认证器和 [报价服务](../samples/JsonRpc.Gateway/Quotes.cs)。认证器应验证完整的 Authorization 头，并在成功时返回包含业务权限的身份。示例分别授予调用和查询权限。

```csharp
using System.Text;
using JsonRpc.Gateway;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;

static async Task ServeAsync(WebApplicationBuilder builder,
    ISharpLinkServerAuthenticator authenticator, CancellationToken stopping)
{
    await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
    {
        Authenticator = authenticator,
        ExtractCredentials = ctx => Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString()),
        Authorize = (identity, method) => method switch
        {
            "sharplink.schema.list" or "sharplink.schema.get" or "sharplink.schema.methods"
                => identity?.HasScope("schema.read") == true,
            _ => identity?.HasScope("quotes.call") == true
        },
        EnableSchemaIntrospection = true,
        CanDiscover = (_, contract) => contract == nameof(IQuotes),
        StreamWindow = 1
    });
    gateway.RegisterPeerContract<IQuoteClient>(
        identity => identity.TenantId == "shop" && identity.HasScope("quotes.callback"), "Client");
    gateway.RegisterService<IQuotes>(new Quotes { Peers = gateway.Peers });

    await using var app = builder.Build();
    app.UseWebSockets();
    app.MapSharpLinkJsonRpc(gateway);
    await app.RunAsync(stopping);
}
```

先完成注册，再启动入口。传入 `app.MapSharpLinkJsonRpc(gateway, "/quotes")` 会把路径改为 `/quotes` 和 `/quotes/ws`。也可以分别映射 `HandleHttpAsync`、`HandleWebSocketAsync`。关闭入口后释放分派器，服务实例和上游客户端由宿主管理。

| 注册方式 | 适用对象 | 注意事项 |
| --- | --- | --- |
| `RegisterService(registration, "json")` | Node 的 `RpcService<IQuotes>` 注册句柄 | 在 Node 声明 `Gateway("json")`、身份策略与暴露范围。每次请求持有服务租约，并通过 Node 的授权和准入检查 |
| `RegisterService<IQuotes>(quotes)` | 当前进程的服务实例 | 通过生成的服务桩调用，同一实例可能并发处理多个请求 |
| `RegisterProxy(proxy)` | 已创建的原生 `RpcProxy<IQuotes>` | 只转发白名单元数据和剩余时间预算。上游使用自身连接身份，网关需独立检查外部调用权限 |
| `RegisterContract(schema, handlers)` | 已有二进制处理器 | 按方法短名匹配，只接受不含输入流的 Unary 和 OneWay。处理器接收和返回符合 Schema 的二进制载荷 |

代理转发需要在网关侧引用可发现的契约。下例中的 `session` 是已经连接的原生会话，`ct` 是启动取消令牌。对同一个契约只选择一种注册方式。

```csharp
var proxy = session.CreateProxy<IQuotes>();
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
gateway.RegisterProxy(proxy);
```

### 从后端自动挂载契约

网关使用一条已认证的 `PeerSession` 按后端目录自动添加和撤下方法。后端须在端点上调用 `AllowDiscovery`，并按凭据和注册范围授权。网关无需引用这些契约的程序集，适用于 NativeAOT。下面的 `upstream` 是已配置拨号端点及凭据并启动的 `SharpLinkNode`。

先注册本地服务，再对同一个分派器调用一次以下方法，完成后启动 JSON 入口。下例只挂载指定的报价契约和库存命名空间下的契约。

```csharp
await using var session = await upstream.OpenSessionAsync("quotes", ct);
await gateway.MountSchemasAsync(session, ["Trading.IQuotes", "Trading.Inventory.*"], ct);
```

允许列表按大小写精确匹配，支持 1 至 512 条规则。`Trading.Inventory.*` 包含子命名空间，不包含 `Trading.InventoryAdmin`，也不能使用单独的 `*`。后端发布新服务后，客户端收到契约清单推送，网关重新查询目录并只下载允许的文档。每份文档最多 256 KiB，所选文档总计最多 16 MiB。网关验证契约 ID、名称、程序集指纹和类型表，只解释数据，不加载后端代码。

远程契约使用全名。本例可用下面的请求调用报价服务。请让 `Authorize` 按完整方法名检查外部身份。启用 JSON 自省后，`CanDiscover` 和 `sharplink.schema.get` 也使用完整契约名。允许列表不会自行开启 JSON 自省。

```json
{"jsonrpc":"2.0","id":3,"method":"Trading.IQuotes.TotalAsync","params":{"units":3,"cents":250}}
```

- 普通调用、通知、上传和双工等流调用沿用 `RegisterProxy` 的准入、剩余截止时间、取消和流控规则。上游只收到 `ForwardedMetadataKeys` 指定的元数据，默认不转发任何键。后端看到的是原生连接的身份。
- 后端通知目录变更时，网关立即隐藏远程路由并刷新。在刷新期间、会话断开、契约撤下、指纹变化或新列表不再授权时，旧路由失效，新请求得到 `-32601`。新目录经完整校验后一次发布。已选定路由的调用保留原方法描述和通道，仍受后端的指纹校验及排空规则约束。
- 保留方法名、重复名称、与本地注册冲突、文档越界或发现失败都会阻止发布整批远程路由。本地服务不受影响。首次挂载失败时调用方收到异常，可以更正规则后重试。运行中刷新失败后，网关从 250 毫秒开始退避，最长 30 秒，收到新推送可提前重试。
- `ct` 只控制初次挂载。关闭 JSON 入口后，先释放网关停止监听，再释放调用方持有的原生会话。会话断开后不会自动改投其他后端。

### 复用写入响应元数据的服务

通过 `RegisterService<T>` 直接注册的服务可以在注入的 `SharpLinkCallContextValue` 上调用 `SetResponseHeaders`（标量结果或空确认）或 `SetResponseTrailers`（服务端输出流）。每次调用可写入一组非空元数据，空集合不占用这次机会。OneWay 没有响应写入端。响应关闭后，保留的上下文也不能再写入。

网关按原生二进制编码计算响应元数据的大小。请求和响应各自受 `MaxMetadataBytes` 限制，默认各 8 KiB。响应写入超限会抛出 `ResourceExhausted`。网关只在服务端校验这些写入。HTTP 响应头、JSON-RPC 结果和流结束通知都不会携带这些内部字段。需要向 JSON 客户端提供的业务信息请放进结果契约。

### 与原生调用共享准入配额

如果同一实例同时接受原生调用和 JSON 调用，可以把原生服务端传给 `AdmissionServer`。下面的片段在本机使用同一个报价实例，服务实现无需修改。实际部署时请沿用上面的认证和授权设置。

```csharp
using SharpLink.Server;

await using var server = SharpLinkServerBuilder.Create()
    .UseTcp(8500, System.Net.IPAddress.Loopback)
    .DisableAutomaticServiceRegistration()
    .ReplaceService<IQuotes>(quotes)
    .UseAdmissionControl(policy => policy.Global.UseConcurrency(20))
    .Build();
await server.StartAsync(ct);

await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
{
    AdmissionServer = server,
    ConfigureAdmission = policy => policy.Global.UseConcurrency(8)
});
gateway.RegisterService<IQuotes>(quotes);
```

例如，8 个 JSON 调用占满网关配额时，两种入口合计仍可接受 12 个原生调用。反过来，若已有 20 个原生调用，JSON 调用也要排队或被拒绝。网关先执行自身策略，再用原生服务端当前的全局、契约、方法和分区策略检查每一项。准入分区可以读取网关验证的身份和合并后的元数据。

- 直接注册的服务、二进制处理器和自省请求都会使用共享准入。服务端更新策略后，新请求读取新配置。已进入准入的请求持有原策略直到执行结束。停用原生准入不会停用网关自身策略。原生服务端未启动或已开始关闭时，绑定到它的直接调用返回 `-32003`。
- `RegisterProxy` 的业务请求经网关自身准入后由上游执行原生准入，即使绑定到同一服务端也只占一次原生配额。需要原生拦截器、依赖作用域或动态注册表时使用代理。共享准入本身不会复制这些行为，也不会共享连接容量、认证或自省设置。
- 网关和服务端都不释放调用方传入的实例。先停止 JSON 入口、等待请求结束并释放网关，再关闭原生服务端，最后释放业务实例。

### 标准输入输出

本地工具可以直接运行 `await gateway.RunStdioAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), credentials, ct)`。`credentials` 是交给认证器的字节，日志应写入标准错误。输入结束时，网关仍会发送普通调用的最后一条响应，等待新信用或对端回调回复的操作则会结束。两个流仍归调用方所有。

从 4.1 起，即使启用自省，stdio 在没有认证身份时也会对 `sharplink.schema.list`、`sharplink.schema.get` 和 `sharplink.schema.methods` 返回 `-32005`。若宿主已通过操作系统权限限定管道两端，可显式设置 `TrustStdioForSchemaIntrospection = true` 保留 4.0 的本地访问方式。已配置的认证器、`Authorize` 和 `CanDiscover` 仍然生效。这项信任不适用于网络连接或会话级回调。

默认的 `JsonRpcStdioFraming.Ndjson` 每行一个 JSON 值，接受 LF、CRLF 和未带换行的最后一行。若对端使用长度前缀，在创建分派器时设置 `StdioFraming = JsonRpcStdioFraming.ContentLength`。会话两端须预先约定相同的模式。请求、回复、流通知和反向请求都使用同一种分帧。

`Content-Length` 模式每帧先发送 ASCII 头部，例如 `Content-Length: 123\r\n\r\n`，随后紧接 123 个 UTF-8 字节。正文可以包含换行。只有一个正整数长度字段，头部总长含结束空行最多 8 KiB，正文受 `MaxJsonPayloadBytes` 限制。长度无效、超限或帧不完整都会终止会话并抛出 `SharpLinkException`。完整帧中的 JSON 解析失败只会得到 `-32700`，之后仍能处理下一帧。

`HandleMessageAsync` 只适合受信任的进程内调用。同一分派器上的这些调用共享取消范围，且不会经过网络认证。不要把多个外部连接直接转到这个方法。

## 认证和契约可见性

- HTTP 在每次请求时验证凭据，WebSocket 在升级前验证。任一端地址不在回环范围或无法确定地址时，入口要求 HTTPS 和 `Authenticator`。未配置提取器时，认证器收到空载荷。
- 浏览器的 WebSocket 请求通常带 `Origin`。默认 `AllowedOrigins` 为空，会拒绝带来源的连接。按需配置精确来源，例如 `AllowedOrigins = ["https://app.example.com"]`。无来源头的客户端仍需满足认证策略。
- `Authorize` 根据认证身份和完整方法名判断调用权限。网络自省还要求显式打开 `EnableSchemaIntrospection`，且认证器须通过 `SharpLinkAuthenticationResult.Authenticate(context)` 返回身份。4.1 起，无身份的 `SharpLinkAuthenticationResult.Success` 仍可访问获准的业务方法，自省会收到 `-32005`。`CanDiscover` 过滤契约列表、单份文档和可调用方法查询。它只影响查询，对业务方法的直接调用仍由 `Authorize` 和服务本身检查。两项策略默认允许，任一策略抛出异常时，该请求返回 `-32007` 并隐藏异常内容。
- 网关自省独立于原生服务端的自省开关。`sharplink.schema.get` 返回已注册的完整契约描述，其中可能包含网关不支持或没有绑定处理器的方法。公开前请检查整份契约。

客户端可以先列出可见的契约名，再读取类型表、参数和方法签名。

```json
{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}
```

```json
{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":{"contract":"IQuotes"}}
```

`list` 无参数，`get` 也接受 `"params":["IQuotes"]`。参数重复、缺失或多余时，查询返回 `-32602`。

网关将 `contractId`、`methodId`、`signatureHash` 和业务 `Int64`、`UInt64` 值写成 JSON 数字。读取时应保留完整的 64 位整数。JavaScript 的 `Number` 只能保证 ±(2⁵³ − 1) 范围内的整数精确，先用普通 `JSON.parse` 再转 `BigInt` 可能已丢失低位。[Node.js 样例](../samples/JsonRpc.Gateway/README.md#64-位整数) 用 `JSON.parse` 的 `context.source` 读取原始整数，用 `JSON.rawJSON` 写回未加引号的十进制数字。

默认返回 4.0 客户端可解码的文档。需要枚举成员名和值时，4.1 客户端可在本次 `get` 请求中指定 `includeEnumMembers`，或按位置发送 `"params":["IQuotes",true]`。

```json
{"jsonrpc":"2.0","id":3,"method":"sharplink.schema.get","params":{"contract":"IQuotes","includeEnumMembers":true}}
```

只有已提供枚举声明的契约才会带上根字段 `enums`。若加入声明后超过单条响应字节上限，网关会回退到旧格式。客户端应检查是否存在这个字段。成员值使用十进制字符串表示，避免大整数丢失精度。这个开关只影响本次查询，同批次和同连接的其他查询仍按各自的参数决定返回内容。

### 查询当前入口可以调用的方法

从 4.1 起，`sharplink.schema.methods` 接受一个契约名，返回按名称排序的完整方法名数组。也可以使用 `"params":["IQuotes"]`。自动挂载的远程契约请传入完整名称，例如 `Trading.IQuotes`。

```json
{"jsonrpc":"2.0","id":4,"method":"sharplink.schema.methods","params":{"contract":"IQuotes"}}
```

网关先检查查询权限和契约可见性，再对每个已绑定方法调用 `Authorize`。例如，某个身份只获准调用报价和订阅报价流两个方法，通过 HTTP 查询时可收到下面的响应。

```json
{"jsonrpc":"2.0","id":4,"result":["IQuotes.TotalAsync"]}
```

通过 WebSocket 或标准输入输出查询时，只有成功协商 `streams/1` 后，`sharplink.schema.methods` 才会列出获准调用的流方法，包括 `IQuotes.WatchAsync`。契约可见但没有适用方法时返回空数组，隐藏或未知契约返回 `-32601`。查询结果反映当时的注册和授权，每次业务请求仍独立执行授权和准入检查。旧版 `list` 和 `get` 的返回格式保持不变。

## 普通请求、通知和批次

方法名区分大小写，格式是 `契约短名.方法名`，保留接口的 `I` 和方法的 `Async` 后缀。重复注册同名契约会失败。`$/` 与 `sharplink.schema.` 前缀由框架使用。

```json
[
  {"jsonrpc":"2.0","id":3,"method":"IQuotes.TotalAsync","params":{"units":3,"cents":250}},
  {"jsonrpc":"2.0","method":"IQuotes.MarkAsync","params":[17]}
]
```

第一项也可写成 `"params":[3,250]`。参数按声明顺序或精确名称提供，省略取消令牌、调用上下文等注入参数。没有业务参数时可以省略 `params`。第二项没有 `id`，是通知。客户端收到的批次响应只有一项。

```json
[{"jsonrpc":"2.0","id":3,"result":750}]
```

使用 `RegisterContract` 手写二进制处理器时，如果请求的根类型是单个标量，必须按 JSON-RPC 2.0 的位置参数格式发送一个元素。例如 `Values.Echo` 接收一个 `Int32` 时可发送以下请求。

```json
{"jsonrpc":"2.0","id":5,"method":"Values.Echo","params":[42]}
```

空数组、多项数组和类型不符的值返回 `-32602`。标量根没有参数名。普通请求的 `params` 只能使用数组、对象或省略。直接传入 `"params":42` 或 `"params":null` 会返回 `-32602`，不会调用处理器。传入可空标量的空值时使用 `"params":[null]`。数组、字典、DTO 和 `Arguments` 根仍按原有结构读取整个 `params`，例如数组根的 `[42]` 就是一项数组，无需再包一层。可空类型按其内部类型区分。

仅含通知的 HTTP 请求返回 204。通知没有方法级结果或错误，不能用来确认业务成功。批次允许并发执行，客户端按 ID 匹配响应。需要先后顺序时，等待前一个调用成功后再发送下一项。

超出批次数量或输入字节上限时，网关拒绝整个请求。累计响应过大时，网关优先把后面的大结果替换为保留原 ID 的 `-32004` 错误。若仍然超限，会返回批次级错误。此时方法和通知可能已经执行，请避免直接重发包含写操作的整个批次。

## 在同一连接上接收流和回调

客户端需持续读取消息，并按消息类别分派。收到带 `method` 的消息时，先区分服务端请求和流通知。收到 `result` 或 `error` 时，再按请求 ID 找到等待方。建议使用短字符串或整数作为请求 ID，`1` 与 `"1"` 属于不同请求，活动 ID 在本会话内必须唯一，`s:` 前缀留给服务端。

下面的连接协商了 1 项的窗口。每行表示一条独立的 WebSocket 文本消息或一行 NDJSON。拨号端为本次调用分配 `d:1`，并在发出请求前登记原请求 ID 与 `call`，以便同一读者在等待其他调用时也能分派通知。

```text
客户端 → {"jsonrpc":"2.0","id":3,"method":"sharplink.capabilities","params":{"extensions":["streams/1"],"maxActiveStreams":2,"maxItemBytes":1024,"window":1}}
服务端 → {"jsonrpc":"2.0","id":3,"result":{"extensions":["streams/1"],"maxActiveStreams":2,"maxItemBytes":1024,"window":1}}
客户端 → {"jsonrpc":"2.0","id":4,"method":"IQuotes.WatchAsync","params":[110,2],"_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"d:1","inputCredit":{}}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"$out","seq":0,"data":110}}
客户端 → {"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:1","slot":"$out","credit":1}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"$out","seq":1,"data":111}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:1","slot":"$out","count":2}}
服务端 → {"jsonrpc":"2.0","id":4,"result":{"call":"d:1","count":2}}
```

- 协商取双方能力交集和较小的限额。每个方向独立递增 `call` 的序号，同一会话内永不复用。流通知不带 ID，原请求 ID 一直保留到最终响应。
- 发起方通过 `outputCredit` 授予输出信用。接收方在 `$/stream/accepted` 的 `params.inputCredit` 中为每个输入槽授予信用。每发送一项扣减一份，消费后用正整数补充。未用信用不得超过协商窗口。半关闭不消耗信用，`count` 必须等于该槽下一项的 `seq`。处理器提前返回时，收到 `$/stream/stop` 的输入槽停止生产，其他槽可继续工作。
- 打开失败时直接返回原 ID 的错误。进入流式处理后，顺序错误、无信用发送、槽名错误或计数不符会使整次调用以 `-32602` 失败。已经交付的输出仍有效，客户端读完这些项后抛出原 ID 的错误。成功终态只发送一次。
- 取消整次调用可发送 `{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"d:1"}}` 或 `{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":4}}`。继续读取原 ID 的终态。取消生效时返回 `-32001`，超时返回 `-32002`。若业务已完成，取消不会回滚结果。迟到的流通知不能重开已结束的调用，断连后也不要自动重放。

### 通过生成代理主动调用客户端

`RegisterPeerContract<IQuoteClient>` 指定异构客户端实现的契约和授权规则。上面的示例将线上的契约名设为 `Client`，因此 `Discount` 方法收到的请求名是 `Client.Discount`。省略别名时使用契约短名。服务端不会因此开放同名方法，自省列表也不会增加该契约。

WebSocket 升级或 stdio 认证成功后，若认证器提供了非空的 `Subject`，且至少一项回调契约授权通过，连接就能通过 `gateway.Peers` 查到。仅注册服务、HTTP POST、仅信任本地管道或无身份认证成功都不会发布会话。回调授权委托需要检查租户、权限和客户端是否支持该契约。初次检查未通过的契约在该连接上一直不可用。获取代理和发起请求时会再次检查。客户端应从建立连接开始持续读取和处理消息。

宿主可以在连接建立后主动请求折扣，无需等待客户端先发出业务请求。下面的代码使用已验证的身份标识选择一个连接。

```csharp
static async Task<int> AskAsync(ISharpLinkPeerRegistry peers, string subject, CancellationToken ct)
{
    if (!peers.TryGetSession(subject, out var session) || session is null)
        throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Client disconnected.");
    return await session.GetProxy<IQuoteClient>().Discount(750, ct);
}
```

`TryGetSession` 按身份轮询，身份标识须在共享注册表内唯一地对应一个主体。业务处理期间需要回调原连接时，请从注入的 `SharpLinkCallContextValue` 获取 `SessionId`，并调用 `peers.TryGetSessionById`。[报价服务](../samples/JsonRpc.Gateway/Quotes.cs) 和 [原生传感器样例](../samples/PeerRpc/Services.cs) 都采用这种写法。代理始终绑定到当前物理连接，断开后重新获取。

默认注册表归网关独立使用。若原生监听器已启用 Peer RPC，可设置 `PeerRegistry = server.Peers`，同一个服务实例即可按会话 ID 回调原生和异构客户端。两端的认证器必须使用相同的身份约定。共享注册表独立于 `AdmissionServer`，原生端点选择器 `GetEndpoint` 仍只选择原生连接。网关只关闭自己管理的会话。

- 支持普通请求、单向通知，以及协商后的上传、输出和双工流。反向流由网关发起，使用独立的 `s:` 请求 ID 和 `l:` 调用序号。客户端发送 `accepted` 并在终态回复一次原请求 ID。两个方向的流调用合计受协商后的 `maxActiveStreams` 限制。反向回调从发起到结束占用 `MaxPendingCallbacks` 配额。
- 通过 `GetProxy<T>()` 发起反向服务端流时，方法超时和 `RequestTimeout` 从调用代理方法时开始计算。首次读取才发送请求。每个返回的流只能取得一次枚举器，即使尚未读取就释放也一样。如需重试，请重新调用方法。
- 网关收到回调结果和流数据时会检查取消状态与剩余时间。请求仍在写出时到达的有效回复可以完成调用。取消或超时后到达的数据不会交给业务代码。正在写出的消息会先写完，因此调用方可能稍后才收到取消或超时错误。
- 反向流调用发出后，网关取消仍在等待回复的请求时会尝试发送带原始 `s:` 请求 ID 的 `$/cancelRequest`，即使客户端尚未发送 `accepted`。客户端应停止对应生产者并释放缓冲。
- 身份、入站元数据和取消令牌不会自动复制到另一条调用。传入取消令牌和 `call.ParentDeadline` 可以把等待时间限制在原调用的范围内。网关还检查方法超时、`RequestTimeout` 和凭据到期时间。提前结束枚举会取消仍在执行的调用。
- `InitiateGoAwayAsync` 先移除会话并停止接受新请求，等待双向在途调用完成后关闭 WebSocket 输出或停止 stdio 会话。在本连接的服务方法内调用该方法时，排空一经启动就返回，让当前方法先完成并发送回复。外部调用方仍可等待同一排空任务，取消等待不会撤销已启动的排空。直接释放会话会取消在途操作。断开的代理不会切换到另一条连接。

### 仅在当前请求内调用 JSON 方法

服务方法可通过 `JsonRpcPeer.Current.InvokeAsync("Client.Discount", utf8Parameters, cancellationToken)` 在当前双向会话中反向调用。参数是 UTF-8 JSON 对象或数组，返回值是独立的 `JsonElement`。该对象只在当前服务调用期间有效，与生成代理共享回调配额。客户端应处理这类请求并回复，即使自己的原始调用仍在等待。

请求发出后，取消 `JsonRpcPeer.Current.InvokeAsync` 只会停止网关本地的等待。对端可能继续执行，网关会忽略迟到的回复。需要通知对端取消时，请通过 `GetProxy<T>()` 调用已声明的方法。生成代理取消仍在等待回复的请求时，会尝试发送 `$/cancelRequest`。

```text
服务端 → {"jsonrpc":"2.0","id":"s:1","method":"Client.Discount","params":{"subtotal":750}}
客户端 → {"jsonrpc":"2.0","id":"s:1","result":375}
```

## 限额和错误处理

默认每条消息或整个批次上限为 1 MiB，批次最多 32 项。`MaxJsonDepth` 限制网关解析传入请求和回调回复时的嵌套深度，默认为 32。输出的 Schema 等文档可能更深，请按实际嵌套层数配置接收端。每个双向会话默认最多有 64 个并发请求、8 条活动流和 32 个待完成回调，每槽窗口上限为 16，`MaxStreamItemBytes` 默认 1 MiB，`MaxBufferedStreamBytes` 默认限制每会话排队的二进制数据为 16 MiB。流调用还受协商后的较小限额约束。未设置 `ConfigureAdmission` 时，分派器允许 256 个并发调用。自定义时可使用 [SharpLink 准入策略](admission-control.md)，网关默认独立计数。需要合并原生配额时请配置 [共享准入](#与原生调用共享准入配额)。

`MaxJsonPayloadBytes` 分别限制两种表示的字节数。网关按 UTF-8 计算输入消息、普通输出消息和整个批次的 JSON 大小。同一上限还适用于网关编码或转发的每份 SharpPack 二进制载荷，包括参数、返回值和流项。两种表示各自检查，大小不相加。

例如，传给 `LabelAsync(string value, int number)` 的 60 万个 ASCII 字符和一个整数可放进默认的 1 MiB JSON 消息。生成的字符串编码采用 UTF-16LE，仅字符内容就占 1,200,000 字节，因此网关会在调用业务方法前返回 `-32004`。

为保证小额度下仍能报告失败，单独发送的错误响应（含批次级错误）有独立的 16 KiB 上限，流控制通知（包括 `accepted`、`credit`、`stop`、`complete`）的上限取配置值和 16 KiB 中的较大值。批次内各项错误仍计入批次总量。

请将代理和客户端接收单个 HTTP 响应体或重组后 WebSocket 文本消息的上限至少设为 `Math.Max(MaxJsonPayloadBytes, 16384)` 字节。若传输层还计入分帧开销，请另留相应空间。例如配置为 4 KiB 时，接收方应允许 16 KiB 的 JSON 内容。按整行计数的 NDJSON 读取器还需为网关写入的换行符预留 1 字节，共 16,385 字节。

`RequestTimeout` 默认两分钟，包含准入和流信用等待。HTTP 头 `X-SharpLink-Timeout-Ms` 或消息中的 `"_meta":{"timeoutMs":1500}` 可缩短预算。HTTP 头或 `_meta` 中的 `X-SharpLink-Meta-Trace` 等字符串条目会转换成小写键 `trace`。同一键重复出现在请求头、消息或两者之间时会返回 `-32602`。两处同时指定超时时采用较短的预算。元数据和凭据各自默认上限为 8 KiB。身份只来自认证器。即使流枚举器的首次 `MoveNextAsync` 同步阻塞，超时或取消也会结束网关对业务结果的等待。尚未退出的处理器会继续持有准入许可和服务租约，直到实际完成。

先检查 HTTP 状态或 WebSocket 升级结果，再解析 JSON-RPC 响应。HTTP 401 常见于认证失败，403 常见于授权或来源拒绝。HTTP 200 仍可能包含方法错误。例如认证通过后，若凭据在准入排队期间先于请求期限失效，网关会释放队列名额并返回 `-32006`（`AuthenticationExpired`），该请求不会进入业务方法。

```json
{"jsonrpc":"2.0","id":9,"error":{"code":-32004,"message":"ResourceExhausted","data":{"code":"ResourceExhausted","detailCode":3}}}
```

按 `error.code`、`error.data.code` 和 `error.data.detailCode` 分支。上例的细分码 3 表示准入并发额度用尽。`-32601` 常见于方法名错误或该调用形态未开放，`-32602` 表示参数错误，`-32002` 表示超时。`EnableDetailedErrors` 默认关闭。

| JSON-RPC 码 | `error.data.code` |
| --- | --- |
| `-32700` / `-32600` | `ProtocolViolation`，分别表示解析失败和请求格式无效 |
| `-32601` | `Unimplemented`、`NotFound` |
| `-32602` | `InvalidArgument`、`OutOfRange` |
| `-32603` | `Internal`、`RemoteError`、`ConnectionClosed`、`HeartbeatTimeout`、`DataLoss`、`AlreadyExists`、`FailedPrecondition` |
| `-32001` / `-32002` | `Cancelled` / `DeadlineExceeded` |
| `-32003` | `Unavailable`、`Aborted`、`RouteRetired`、`NotPrepared` |
| `-32004` | `ResourceExhausted` |
| `-32005` / `-32006` | `AuthenticationRejected` / `AuthenticationExpired` |
| `-32007` | `AuthorizationDenied`、`PermissionDenied` |

客户端回复反向请求时可以带上同样的结构化错误。网关仅在名称与外层数字码匹配时采用 `data.code`，并保留有效的 16 位无符号 `detailCode`。更多说明见 [RFC-004](rfc/4.0/RFC-004-cross-language-and-jsonrpc-interop.md) 和 [错误细分码](error-details.md)。
