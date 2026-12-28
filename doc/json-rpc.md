# 用 JSON-RPC 2.0 调用 SharpLink 服务

脚本、浏览器和已有 JSON-RPC 客户端可以通过 `SharpLink.Interop.JsonRpc` 调用 C# 服务。网关在独立入口解析 JSON，按生成的 Schema 转换参数和结果。原生端口继续使用 [Protocol v3](protocol-v3.md)。需要从 .NET 上传流或调用双工流时，请看 [Schema 与 DynamicClient](schema-dynamic-client.md)。

想先跑通请求，可以直接使用 [Python 和 Node.js 报价样例](../samples/JsonRpc.Gateway/README.md)。下文使用其中的 `IQuotes` 契约。

## 选择入口

| 调用场景 | 宿主入口 | 客户端发送的内容 |
| --- | --- | --- |
| 普通调用、通知、批次 | 默认 HTTP POST `/rpc` | 请求体是一个 JSON 对象或非空数组 |
| 还需要取消、服务端流或反向请求 | 默认 WebSocket `/rpc/ws` | 每条 WebSocket 文本消息包含一个完整 JSON 值，允许分片 |
| 本地子进程或命令行工具 | `RunStdioAsync` | UTF-8 NDJSON，每行一条消息，支持双向会话 |

HTTP 的每次 POST 互相隔离。WebSocket 和 NDJSON 各自维护会话状态，批次中的单项不能打开输出流。4.0 的 JSON 入口不支持客户端输入流、双工流、WebSocket 二进制消息或标准输入输出的 `Content-Length` 分帧。

## 接入已有宿主

在 ASP.NET Core 项目中使用同一版本的包。契约所在的项目需要 `SharpLink.Sdk`，并为接口添加 `[RpcContract, SharpLinkDiscoverable]`。生成器会在编译时检查类型布局。

```sh
dotnet add package SharpLink.Sdk --version 4.0.0
dotnet add package SharpLink.Interop.JsonRpc --version 4.0.0
```

下面的函数接收应用已有的 SharpLink 认证器和 [报价服务](../samples/JsonRpc.Gateway/Quotes.cs)。认证器应验证完整的 Authorization 头，并在成功时返回包含业务权限的身份。示例分别授予调用和查询权限。

```csharp
using System.Text;
using JsonRpc.Gateway;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;

static async Task ServeAsync(WebApplicationBuilder builder, IQuotes quotes,
    ISharpLinkServerAuthenticator authenticator, CancellationToken stopping)
{
    await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
    {
        Authenticator = authenticator,
        ExtractCredentials = ctx => Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString()),
        Authorize = (identity, method) => method switch
        {
            "sharplink.schema.list" or "sharplink.schema.get" => identity?.HasScope("schema.read") == true,
            _ => identity?.HasScope("quotes.call") == true
        },
        EnableSchemaIntrospection = true,
        CanDiscover = (_, contract) => contract == nameof(IQuotes),
        StreamWindow = 1
    });
    gateway.RegisterService<IQuotes>(quotes);

    await using var app = builder.Build();
    app.UseWebSockets();
    app.MapSharpLinkJsonRpc(gateway);
    await app.RunAsync(stopping);
}
```

先完成注册，再启动入口。传入 `app.MapSharpLinkJsonRpc(gateway, "/quotes")` 会把路径改为 `/quotes` 和 `/quotes/ws`。也可以分别映射 `HandleHttpAsync`、`HandleWebSocketAsync`。关闭入口后释放分派器，服务实例和上游客户端由宿主管理。

| 注册方式 | 适用对象 | 注意事项 |
| --- | --- | --- |
| `RegisterService<IQuotes>(quotes)` | 当前进程的服务实例 | 通过生成的服务桩调用，同一实例可能并发处理多个请求 |
| `RegisterProxy(proxy)` | 已创建的原生 `RpcProxy<IQuotes>` | 转发元数据和剩余时间预算。上游使用自身连接身份，网关需独立检查外部调用权限 |
| `RegisterContract(schema, handlers)` | 已有二进制处理器 | 按方法短名匹配，只接受不含输入流的 Unary 和 OneWay。处理器接收和返回符合 Schema 的二进制载荷 |

代理转发需要在网关侧引用可发现的契约。下例中的 `client` 是已经连接的原生客户端，`ct` 是启动取消令牌。对同一个契约只选择一种注册方式。

```csharp
var proxy = client.CreateProxy<IQuotes>();
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
gateway.RegisterProxy(proxy);
```

本地工具可以直接运行 `await gateway.RunStdioAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), credentials, ct)`。`credentials` 是交给认证器的字节，日志应写入标准错误。输入结束时，网关仍会发送普通调用的最后一条响应，等待新信用或对端回调回复的操作则会结束。两个流仍归调用方所有。

`HandleMessageAsync` 只适合受信任的进程内调用。同一分派器上的这些调用共享取消范围，且不会经过网络认证。不要把多个外部连接直接转到这个方法。

## 认证和契约可见性

- HTTP 在每次请求时验证凭据，WebSocket 在升级前验证。任一端地址不在回环范围或无法确定地址时，入口要求 HTTPS 和 `Authenticator`。未配置提取器时，认证器收到空载荷。
- 浏览器的 WebSocket 请求通常带 `Origin`。默认 `AllowedOrigins` 为空，会拒绝带来源的连接。按需配置精确来源，例如 `AllowedOrigins = ["https://app.example.com"]`。无来源头的客户端仍需满足认证策略。
- `Authorize` 根据认证身份和完整方法名判断调用权限。网络自省还要求显式打开 `EnableSchemaIntrospection` 并完成认证。`CanDiscover` 同时过滤列表和单份文档。它只影响查询，对业务方法的直接调用仍由 `Authorize` 和服务本身检查。
- 网关自省独立于原生服务端的自省开关。查询返回已注册的完整契约描述，其中可能包含网关不支持或没有绑定处理器的方法。公开前请检查整份契约。

客户端可以先列出可见的契约短名，再读取类型表、参数和方法签名。

```json
{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}
```

```json
{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":{"contract":"IQuotes"}}
```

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

仅含通知的 HTTP 请求返回 204。通知没有方法级结果或错误，不能用来确认业务成功。批次允许并发执行，客户端按 ID 匹配响应。需要先后顺序时，等待前一个调用成功后再发送下一项。

超出批次数量或输入字节上限时，网关拒绝整个请求。累计响应过大时，网关优先把后面的大结果替换为保留原 ID 的 `-32004` 错误。若仍然超限，会返回批次级错误。此时方法和通知可能已经执行，请避免直接重发包含写操作的整个批次。

## 在同一连接上接收流和回调

客户端需持续读取消息，并按消息类别分派。收到带 `method` 的消息时，先区分服务端请求和流通知。收到 `result` 或 `error` 时，再按请求 ID 找到等待方。建议使用短字符串或整数作为请求 ID，`1` 与 `"1"` 属于不同请求，活动 ID 在本会话内必须唯一，`s:` 前缀留给服务端。

以下交互使用窗口为 1 的配置。每行都是一条独立的 WebSocket 文本消息或 NDJSON 消息。`st:1` 是示例值，客户端应原样使用服务端返回的标识。

```text
客户端 → {"jsonrpc":"2.0","id":4,"method":"IQuotes.WatchAsync","params":[110,2]}
服务端 → {"jsonrpc":"2.0","id":4,"result":{"streamId":"st:1"}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/item","params":{"streamId":"st:1","seq":0,"data":110}}
客户端 → {"jsonrpc":"2.0","method":"$/stream/credit","params":{"streamId":"st:1","credit":1}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/item","params":{"streamId":"st:1","seq":1,"data":111}}
服务端 → {"jsonrpc":"2.0","method":"$/stream/complete","params":{"streamId":"st:1","count":2}}
```

- 打开流的请求得到确认后，原请求 ID 可以复用。后续只用 `streamId` 管理该流。检查从 0 开始的 `seq` 和最终 `count`，并检查完成通知中可选的 `params.error`。
- `StreamWindow` 同时决定初始信用和未使用信用的上限。每发送一项扣减一个信用，客户端消费后再补充正整数额度。没有信用时暂停发送。超额补充会取消该流。
- 要提前结束已确认的流，发送 `{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"streamId":"st:1"}}`，继续读取完成通知。
- 取消尚未返回的请求时，发送 `{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":8}}`。控制消息本身没有 ID。原请求通常返回 `-32001`。已经完成的请求不会回滚，复用 ID 后也不要再发送指向旧请求的取消消息。

服务方法可通过 `JsonRpcPeer.Current.InvokeAsync("Client.Discount", utf8Parameters, cancellationToken)` 在当前双向会话中反向调用。参数是 UTF-8 JSON 对象或数组，返回值是独立的 `JsonElement`。客户端应处理这类请求并回复，即使自己的原始调用仍在等待。

```text
服务端 → {"jsonrpc":"2.0","id":"s:1","method":"Client.Discount","params":{"subtotal":750}}
客户端 → {"jsonrpc":"2.0","id":"s:1","result":375}
```

## 限额和错误处理

默认每条消息或整个批次上限为 1 MiB，深度 32，批次最多 32 项。每个双向会话默认最多有 64 个并发请求、8 条活动流和 32 个待完成回调，每条流的窗口为 16。未设置 `ConfigureAdmission` 时，分派器允许 256 个并发调用。自定义时可使用 [SharpLink 准入策略](admission-control.md)，网关独立计数。

`MaxJsonPayloadBytes` 按 UTF-8 字节数限制输入、普通输出和整个批次的 JSON 内容。为保证小额度下仍能报告失败，单独发送的错误响应（含批次级错误）有独立的 16 KiB 上限，`$/stream/complete` 的上限取配置值和 16 KiB 中的较大值。批次内各项错误仍计入批次总量。

请将代理和客户端接收单个 HTTP 响应体或重组后 WebSocket 文本消息的上限至少设为 `Math.Max(MaxJsonPayloadBytes, 16384)` 字节。若传输层还计入分帧开销，请另留相应空间。例如配置为 4 KiB 时，接收方应允许 16 KiB 的 JSON 内容。按整行计数的 NDJSON 读取器还需为网关写入的换行符预留 1 字节，共 16,385 字节。

`RequestTimeout` 默认两分钟，包含准入和流信用等待。HTTP 头 `X-SharpLink-Timeout-Ms` 或消息中的 `"_meta":{"timeoutMs":1500}` 可缩短预算。HTTP 头或 `_meta` 中的 `X-SharpLink-Meta-Trace` 等字符串条目会转换成小写键 `trace`。避免重复设置同一键。元数据和凭据各自默认上限为 8 KiB。身份只来自认证器。超时或取消会结束等待，仍在执行的异步方法会继续持有准入许可，直到实际完成。

先检查 HTTP 状态或 WebSocket 升级结果，再解析 JSON-RPC 响应。HTTP 401 常见于认证失败，403 常见于授权或来源拒绝。HTTP 200 仍可能包含方法错误。例如认证通过后，若凭据在准入排队期间先于请求期限失效，网关会释放队列名额并返回 `-32006`（`AuthenticationExpired`），该请求不会进入业务方法。

```json
{"jsonrpc":"2.0","id":9,"error":{"code":-32004,"message":"ResourceExhausted","data":{"code":"ResourceExhausted","detailCode":3}}}
```

按 `error.code`、`error.data.code` 和 `error.data.detailCode` 分支。上例的细分码 3 表示准入并发额度用尽。`-32601` 常见于方法名错误或该调用形态未开放，`-32602` 表示参数错误，`-32002` 表示超时。完整映射见 [RFC-004](rfc/4.0/RFC-004-cross-language-and-jsonrpc-interop.md) 和 [错误细分码](error-details.md)。`EnableDetailedErrors` 默认关闭。
