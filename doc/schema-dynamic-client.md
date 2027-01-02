# 在没有本地契约程序集时调用 SharpLink

`SharpLink.DynamicClient` 让 .NET 程序通过已认证的原生连接发现方法，并以 UTF-8 JSON 提供参数、读取结果。客户端在本地转换 JSON，网络上传输 Protocol v4 的二进制 RPC 载荷。服务端只公开数据描述，客户端无需下载契约 DLL，也无需运行时编译。

| 目标 | 选择 |
| --- | --- |
| 列举契约或保存原始 UTF-8 文档 | `PeerSession` 的 `ListSchemasAsync`、`GetSchemaAsync` |
| 解码、校验或手工构造契约描述 | `SharpLink.Schema` 包及同名命名空间 |
| 运行期按名称调用，支持客户端流与双工流 | 本文的 `SharpLink.DynamicClient` |
| 在开发或 CI 阶段生成可审查的 C# 源码 | [sharplink pull](cli.md) |
| 用 Python、浏览器或 Node.js 发送 JSON 消息 | [JSON-RPC 网关](json-rpc.md) |

## 运行完整示例

在仓库根目录运行 [Inventory 示例](../test/SharpLink.DynamicClient.AotSmoke/Program.cs)。它在同一进程内启动命名管道服务和独立客户端，客户端使用空的生成清单。示例覆盖生成的 DTO、按名称提供参数、单向通知、两条输入流、双工流、取消和失效的程序集指纹。

```sh
dotnet run --project test/SharpLink.DynamicClient.AotSmoke -c Release
```

预期输出为 `DYNAMIC_CLIENT_AOT_SMOKE_PASS`。要验证 NativeAOT，请安装当前平台的原生链接工具链，再发布并运行生成的可执行文件。

```sh
dotnet publish test/SharpLink.DynamicClient.AotSmoke -c Release --use-current-runtime \
  --self-contained true -p:PublishAot=true -o artifacts/dynamic-client
./artifacts/dynamic-client/SharpLink.DynamicClient.AotSmoke
```

### 无本地契约的 Node 客户端

准备好同一提交的 [5.0 库包](nuget-package-boundaries.md) 后，可在 Linux 上单独运行跨进程验证。

```sh
python3 -B eng/verify-v5-dynamic.py artifacts/nuget --framework net10.0 --output artifacts/dynamic-net10.json
python3 -B eng/verify-v5-dynamic.py artifacts/nuget --framework net11.0 --output artifacts/dynamic-net11.json
```

仅[服务进程](../eng/v5-consumers/DynamicHost.cs)编译契约和静态代理。[动态客户端](../eng/v5-consumers/DynamicPeer.cs)分别使用 NativeAOT 解释器和 JIT Emit，通过已认证的本机命名管道访问同一服务，逐项核对字典与可空库存、双输入求和及双工输出。客户端还会尝试用另一租户的会话绑定已有文档，服务必须拒绝。结果文件记录包摘要、三个进程报告的目标框架、运行时标识和执行模式，以及冷发现、首次绑定、计划创建和首次普通调用的耗时。首次调用后预热 100 次，随后记录 100 次普通调用的原始计时和批次平均耗时。这些计时只用于定位各阶段开销。

Windows 上的可执行文件带 `.exe` 后缀。在独立客户端项目中只需安装同版本的动态调用包，它会引入 `SharpLink.Core` 和 `SharpLink.Schema`。

```sh
dotnet add package SharpLink.DynamicClient --version 5.0.0
```

## 服务端发布只读 Schema

在引用 `SharpLink.Sdk` 的契约项目中添加 `[SharpLinkDiscoverable]`。以下是示例中的部分方法，完整定义见 [IInventory](../test/SharpLink.DynamicClient.AotSmoke/Program.cs)。

```csharp
using SharpLink.Abstractions;
using SharpLink.Sdk;

[RpcContract, SharpLinkDiscoverable(Version = "1")]
public interface IInventory : IService
{
    [NonCancellable]
    ValueTask<Line> QuoteAsync(Line line, int multiplier);

    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, CancellationToken cancellationToken);
}

public sealed record Line(string Name, int[] Quantities, int? Limit);
```

生成器把契约描述写入本地清单。可通过 `SharpLinkGeneratedSchemas.Get<IInventory>()` 读取 UTF-8 字节。没有可发现描述时，返回的 `ReadOnlySpan<byte>` 为空。添加特性本身不会开启远端查询。

如果一个契约项目内的所有 RPC 接口都需要生成 Schema，可在该项目中显式设置以下 MSBuild 属性。默认关闭。已标记的接口保留自身的 `Version`，其余接口使用空版本。项目选项只控制本地编译产物，服务端仍需配置认证与允许列表。

```xml
<PropertyGroup>
  <SharpLinkGenerateContractSchemas>true</SharpLinkGenerateContractSchemas>
</PropertyGroup>
```

在引用 `SharpLink.Core` 的宿主中发布实例。以下片段假定 `inventory` 是服务实例，`authenticator` 会校验握手凭据并返回包含权限的 `SharpLinkAuthenticationContext`。两端使用相同的本地管道名 `pipeName`。

```csharp
using SharpLink;

await using var server = SharpLinkNode.CreateBuilder()
    .ListenPipe("inventory", pipeName)
    .Authenticate("inventory", authenticator)
    .AllowDiscovery("inventory").Build();
await using var publication = await server.CreateServiceAsync<IInventory>(
    inventory, Expose.On("inventory").RequireScope("schema.read"), ct);
await server.StartAsync(ct);
```

每次查询均读取当前获准访问的契约。列表超过 `NodeLimits.MaxSchemaListBytes` 时查询失败，已知契约 ID 的客户端仍可直接获取单个文档。

## 复用持久化的 Schema

请将发现条目与生成的 UTF-8 文档一起保存。文档里的 `assemblyHash` 必须与发布清单、发现条目的程序集指纹一致。程序集发生变化时应重新获取文档。只替换条目会使旧计划在准备或调用时返回 `FailedPrecondition`。手写且缺少绑定信息的描述仍可用于离线布局检查。

`codecIdentity` 是方法最终编解码器选择的 128 位标识，写成 32 位小写十六进制。生成器和读取器用它与实际可达的请求、返回值、命名流及其嵌套字段计算方法签名。交换同类型流的名称或改变集合元素的可空性都会使原签名失效。只裁剪不可见方法并重排类型索引不会影响保留下来的签名。可选标签字段的引用注解参与投影签名，只有影响编解码的约束才改变程序集的物理身份。

这些标识用于核对契约版本。每次连接仍需在当前会话上完成授权和绑定。

## 客户端连接和绑定

`credentials` 为与服务端约定的 `ReadOnlyMemory<byte>`，`ct` 为调用方的取消令牌。保留连接直到全部请求和流结束。

```csharp
using System.Text.Json;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.DynamicClient;
using SharpLink.Schema;

await using var node = SharpLinkNode.CreateBuilder()
    .UseGeneratedManifests([])
    .DialPipe("store", pipeName)
    .UseCredentials("store", SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult(credentials)))
    .Build();
await node.StartAsync(ct);
await using var client = await node.OpenSessionAsync("store", ct);

var inventory = await SharpLinkDynamicClient.CreateAsync(client, "IInventory", ct);
var reply = await inventory.InvokeAsync("QuoteAsync",
    """{"multiplier":3,"line":{"Name":"茶","Quantities":[2,3],"Limit":null}}"""u8.ToArray(),
    cancellationToken: ct);
using var value = JsonDocument.Parse(reply);
Console.WriteLine(value.RootElement.GetProperty("Limit").GetInt32()); // 15
```

`UseGeneratedManifests([])` 显式使用空清单，适合无需本地契约的工具。混用强类型代理时省略此配置。动态视图通过 `ISharpLinkSchemaPeer` 获取文档和通道，连接生命周期由调用方管理。

`CreateAsync(client, "IInventory", ct)` 先列目录，再按 ID 取文档。不含点号的名称必须在可见目录中唯一。例如，同时公开全局契约 `IInventory` 和 `Shop.IInventory` 时，传入 `"IInventory"` 会返回 `InvalidArgument`。用 `"Shop.IInventory"` 选择命名空间内的契约，用 ID 或发现文档选择全局契约。

已知非零契约 ID 时，`CreateAsync(client, contractId, ct)` 直接获取文档。首个调用会按需绑定，也可先执行 `await inventory.PrepareAsync(TimeSpan.FromSeconds(5), ct)`，在接收业务流量前发现绑定错误。

动态视图会在实际调用的连接上核对契约程序集指纹。重新连接后，如果服务器公布的指纹与缓存文档不一致，请重新获取文档。旧版强类型代理即使仍能调用兼容方法，也不能替代这项核对。

同一条连接可以同时使用旧版生成代理和新版动态视图。如果旧代理只绑定了新版契约的一部分方法，动态视图会单独取得完整绑定。两份绑定都计入会话的绑定和方法路由上限。替换或卸载服务后，旧绑定按各自的生命周期退役。

### 在纯 Schema 客户端切换服务代次

服务端在 `StageCanaryAsync` 发布候选前检查原有方法的 Schema。R2 必须能接收 R1 声明允许的请求和输入流，R1 视图必须能读取 R2 的结果和输出流。检查会深入嵌套字段、集合元素和字典值。相同程序集指纹下，两代视图可能绑定任意一代，必须双向兼容。

例如，原结果的可选字段从 `string` 放宽到 `string?`，或从 `List<string>` 放宽到 `List<string?>`，原生签名可能不变，但旧视图会拒绝空值。服务端以 `MethodConflict` 拒绝这次灰度，保留 R1 声明和授权。迁移时可保留原方法，为新返回结构单独增加方法。旧契约带有生成的 Schema 时，请让候选也生成 Schema。

`BuildSchemaOnlyClient()` 创建的客户端可以在没有本地生成代理时独立绑定两代。以一条就绪连接为例，先在 R1 仍是当前服务时准备视图。下面的片段还需要导入 `SharpLink.Abstractions.Versioning`。

```csharp
await inventory.PrepareAsync(TimeSpan.FromSeconds(5), ct);
var id = inventory.Schema.ContractId;
var split = new SharpLinkWeightedGenerationRouter(5);
client.WatchCanary(id, split);
```

服务端发布兼容的 R2 后，已订阅的客户端在后台尝试取得第二份授权。通知仅报告目录变化，服务端不能通过通知设置比例。需要自行决定绑定时机时，省略订阅，在发布后使用 `await client.PrepareCanaryAsync(id, split, ct)` 并检查布尔返回值。多条连接时将对应的 `client.GetVersionConnections()` 选择器传给每项操作。

- 握手成功后，完整版本清单仍可能超出单帧或发送队列的限制。此时保留原授权，后台等待本连接目录更新或重新订阅。主动调用 `PrepareCanaryAsync` 可立即重查，容量仍不足时会报告 `ResourceExhausted`。临时查询冲突仍会重试。[容量示例](generation-lifecycle.md#inventory-capacity-while-watching)
- 两代可用期间，`split.CanaryWeightPercent = 50` 调整后续请求的比例。调用 `split.RollbackToPrimary()` 即可把后续请求送回 R1，保留两份授权。在途调用和流继续由已选代次完成。
- 确认稳定后执行 `await client.PromoteCanaryAsync(id, ct)` 保留 R2，或执行 `await client.DiscardCanaryAsync(id, ct)` 保留 R1，均需检查返回值。只想停止后台订阅时调用 `client.WatchCanary(id, null)`。已绑定的候选仍然有效。
- 新的独立 Schema 视图使用[严格指纹绑定](protocol-v3.md#严格指纹绑定)。升级时先更新服务端。即使本地目录通知有延迟，服务端也不会仅凭历史兼容指纹把新视图绑定到其他版本。若收到 `FailedPrecondition`，请按当前目录重新发现并准备视图。
- 首次共用静态代理授权时，客户端用同一连接的版本清单核对授权的实际服务代次。代理可能已按方法签名绑定旧版，授权回显的指纹不能证明它绑定了新版。核验结果可在同一授权上复用。如果目标不符、清单不可见、超出容量或查询通道正忙，视图会按自己的指纹申请独立授权，额外占用路由配额。配额不足时准备失败，原代理的授权继续有效。撤回 R2 后，绑定在 R2 上的新视图不能降级调用 R1，需要重新获取 R1 文档。
- 指纹变化时，只有在原连接上完成过准备或成功验证的视图可沿用旧授权。订阅生效且 R1 授权仍有效时，该视图在检查 R2 期间继续调用 R1。即使 R3 目录先于 R2 退役通知到达，已经回滚到 R1 的调用也能继续。仍选中已撤离 R2 的请求可能失败，客户端不会为此自动重发。共用静态代理绑定的视图跟随该代理的选路策略。独立视图只使用自己的授权。即使同一连接上已有可用代理，用旧文档新建的视图也不能继承该例外。重连后必须使用与当前公布指纹一致的文档。
- 同一个程序集指纹可能在多次发布后再次出现。例如 R0 使用 A，R1 使用 B，R2 再次使用 A。首次绑定 A 时，服务端优先选择实际声明 A 的 R2。若两代都声明 A，默认仍选主代。若原 A 视图已经晋升到 B 并保留原声明，新建的 A 视图不能借用这份授权，准备时会收到 `FailedPrecondition`。原视图仍按已有策略调用。在原连接上调用 `PrepareCanaryAsync` 绑定 R2，再调用 `PromoteCanaryAsync` 并确认成功后，重试新视图的 `PrepareAsync`。若需继续让原视图调用 B，可在另一条连接上发现和调用 R2。
- R2 必须接受原视图的全部方法编号及签名。手动晋升或 R1 撤离后自动接管时，原视图仍只包含旧方法。要使用新增方法，请重新发现并准备完整 R2 视图。在同一连接上，这会向已接管的 R2 再请求一次绑定，校验原有签名和新声明。成功后，旧视图不能再发起新调用。自动接管保留订阅，更新方法表时以提交时仍有效的订阅为准。如果下一代已经绑定，请先完成该轮晋升或丢弃，或在另一条连接上使用新文档。
- 同一连接上若已有独立的强类型绑定，则由它管理该契约的灰度策略。独立视图保留自己的完整方法表。准备灰度时，客户端会为已经绑定在同一 R1 上的独立视图另取一份 R2 授权，按视图声明校验全部方法。该视图在明确晋升前仍使用 R1。若视图在灰度准备之后才绑定，或预先取授权时绑定通道正忙，晋升会先补做这次精确绑定。如果路由配额不足，独立视图未取得 R2 授权，晋升会失败。即使随后丢弃强类型候选，已验证的独立视图也能继续使用自己的 R1 授权。首次准备恰好遇到已提交的晋升时，会在原超时预算内等待释放完成。纯 Schema 视图正在订阅或双绑时，应先结束该流程，再为同一契约添加强类型绑定。
- 客户端注销动态强类型契约并确认 `ReferencesReleased` 后，同一连接上已准备的独立视图仍可使用。若两份授权原本指向同一服务代次，且本地没有重新注册该契约，`WatchCanary` 或 `PrepareCanaryAsync` 发现更新代次时会先释放旧代理的授权，再用独立视图自己的方法签名申请候选。已有候选时请先完成晋升或丢弃。释放开始后，取消本次准备不会恢复旧代理的授权。视图可以再次申请候选。
- [服务端初始选路](generation-lifecycle.md#assigning-new-bindings-on-the-server)仅作用于未指定代次的新绑定。已有长连接上的逐请求比例、元数据选择和健康回滚均由本地客户端决定。

### 只读查询和多连接

`ListSchemasAsync` 返回的条目包含完整契约名、契约 ID 和程序集指纹。`GetSchemaAsync` 返回 `SharpLinkSchemaDocument`，其中 `Entry` 保留绑定身份，`Utf8Json` 是原始描述。下面的写法适用于仅有一条就绪连接的客户端。

```csharp
var entries = await client.ListSchemasAsync(ct);
var entry = entries.Single(item => item.ContractName == "SharpLink.DynamicClient.AotSmoke.IInventory");
var document = await client.GetSchemaAsync(entry.ContractId, ct);
if (document.Entry != entry)
    throw new InvalidOperationException("发现期间服务已更换，请重新查询。");

var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
foreach (var method in schema.Methods)
    Console.WriteLine($"{method.Name} {method.Kind}");
var view = SharpLinkDynamicClient.Create(client, document);
```

连接池中有多条就绪连接时，从 `client.GetVersionConnections()` 选择具体的 `connection`，然后在同一条物理连接上执行 `ListSchemasAsync(connection, ct)` 和 `GetSchemaAsync(connection, entry.ContractId, ct)`。通过上面的 `Create(client, document)` 构建视图。查询选择器只指定读取目录的连接，不会把业务流量固定在该连接。

缓存时保留完整的 `SharpLinkSchemaDocument`。仅保存 JSON 会丢失绑定所需的程序集指纹。`Version` 是契约作者提供的标签。客户端会核对目录与文档的身份，以及绑定时的远端指纹。换代或重连后如果身份不匹配，请重新发现、检查新签名并创建新视图。既有视图不会自动切换到新 Schema。

## 按调用形态选择方法

传给动态视图的是方法短名，例如 `QuoteAsync`。普通参数可以写成按声明顺序排列的数组或按名称索引的对象。只传普通业务参数，排除流、取消令牌和上下文。没有普通参数时省略 `utf8Arguments`，也可以传 `{}` 或 `[]`。

| 调用形态 | 动态 API | 返回给应用的内容 |
| --- | --- | --- |
| Unary、无输入流的 OneWay | `InvokeAsync` | 单个 UTF-8 JSON 值 |
| 服务端流 | `InvokeServerStreamingAsync` | 每项一份独立的 UTF-8 JSON 字节数组 |
| 单条或多条输入流，返回普通结果或 OneWay | `InvokeClientStreamingAsync` | 单个 UTF-8 JSON 值 |
| 输入和输出都为流 | `InvokeDuplexStreamingAsync` | 可异步枚举的 UTF-8 JSON 值 |

无业务返回值和 OneWay 都返回 JSON 字面量 `null` 对应的字节。OneWay 只表示本地接受了发送请求。各方法可以另外传入 `metadata` 和 `cancellationToken`。

### 区分不可变数组的默认值和空值

对于生成的 `System.Collections.Immutable.ImmutableArray<T>` 声明，使用 `{"$default":true}` 表示 `default(ImmutableArray<T>)`。标记对象只允许这一个字段。空数组仍写作 `[]`，使用 `Bytes` 布局的空字节数组仍写作 Base64 空串 `""`。对于 `ImmutableArray<T>?`，JSON 的 `null` 表示外层没有值。参数、结果、DTO 字段、集合元素和流消息遵循同一规则。

升级动态客户端后，如果此前在独立转码时用 `null` 表示不可变数组的默认值，请改用上述标记。普通数组、列表和字节序列的可空性保持不变。旧 Schema 可继续使用，原生调用仍然收发相同的二进制计数。

### 直接传入 JSON 节点和字典

已有 `JsonNode` 时可以直接使用节点接口（Mode 2a）。节点只在本地适配。调用仍会使用同一份已校验的 Schema、原生绑定和二进制编解码器。以下代码接续前面的 `inventory` 示例。

```csharp
using System.Text.Json.Nodes;

var source = JsonNode.Parse("""
    {"multiplier":3,"line":{"Limit":null,"Name":"茶","Quantities":[2,3]}}
    """)!;
var first = await inventory.InvokeNodeAsync("QuoteAsync", source, cancellationToken: ct);
Console.WriteLine(first!["Limit"]!.GetValue<int>()); // 15

var named = new Dictionary<string, JsonNode?>
{
    ["multiplier"] = 7,
    ["line"] = source["line"]
};
var second = await inventory.InvokeNamedAsync("QuoteAsync", named, cancellationToken: ct);
Console.WriteLine(second!["Limit"]!.GetValue<int>()); // 35
```

参数名和嵌套字段名都区分大小写，书写顺序任意。字典可以引用已有树的子节点，调用不会移动它们。参数向量传入 `null` 表示没有普通参数。要传一个值为 null 的参数，请在对象中显式写出该字段。返回 JSON 的 null 对应 C# 的 `null`，单向调用与空确认也遵循这个规则。

节点流使用 `InvokeNodeServerStreamingAsync`、`InvokeNodeClientStreamingAsync` 和 `InvokeNodeDuplexStreamingAsync`。每条输入流是 `IAsyncEnumerable<JsonNode?>`，字典的键为流参数名。输出流逐项产生独立节点。单个流元素为 `null` 时仍会按照 Schema 校验可空性。

如果输入已经是 UTF-8 JSON，前面的字节接口（Mode 2b）通过 `Utf8JsonReader` 和 `Utf8JsonWriter` 直接转码，省去节点树的构建。按名重排字段、写入长度前缀和保存结果仍会使用缓冲区。两条路径都支持 NativeAOT，均不解析远端 CLR 类型或加载远端程序集。

### 两条命名输入流

输入字典按参数名精确匹配，顺序任意。每条流的每个元素是一份完整的 UTF-8 JSON 值。以下调用使用两条都产生 2 和 3 的流，普通参数只有 `offset`。示例服务用 `5 + (2 + 3) + 3 × (2 + 3)` 得到 25。

```csharp
static async IAsyncEnumerable<ReadOnlyMemory<byte>> Items()
{
    yield return "2"u8.ToArray();
    await Task.Yield();
    yield return "3"u8.ToArray();
}

var streams = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>
{
    ["right"] = Items(),
    ["left"] = Items()
};
var sum = await inventory.InvokeClientStreamingAsync("SumAsync", streams,
    """{"offset":5}"""u8.ToArray(), cancellationToken: ct);
using var total = JsonDocument.Parse(sum);
Console.WriteLine(total.RootElement.GetInt32()); // 25
```

双工调用也使用相同的字典格式。给示例的 `DoubleAsync` 只提供名为 `left` 的流。不要在等待所有输入发送完毕后才开始消费输出，及时枚举可以让原生流控继续推进。

```csharp
var input = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> { ["left"] = Items() };
await foreach (var bytes in inventory.InvokeDuplexStreamingAsync("DoubleAsync", input, cancellationToken: ct))
{
    using var item = JsonDocument.Parse(bytes);
    Console.WriteLine(item.RootElement.GetInt32()); // 4、6
}
```

## 类型、资源边界和排错

使用 `using SharpLink.Schema;` 导入契约模型和校验器。使用旧命名空间限定类型名的代码需将 `SharpLink.Abstractions.SharpLinkContractSchema` 等模型改为 `SharpLink.Schema.SharpLinkContractSchema` 等新名称并重新编译。原生查询返回的 `SharpLinkSchemaEntry` 和 `SharpLinkSchemaDocument` 仍属于 `SharpLink.Abstractions`。已有 UTF-8 文档可直接读取。

`SharpLinkSchemaCodec.Decode` 与 `Encode` 会验证类型引用和布局。手工构造的 `SharpLinkContractSchema` 可用 `SharpLinkSchemaValidator.Validate` 单独检查。`SharpLinkSchemaValidationOptions` 限制每份文档最多 256 KiB、512 个类型、256 个方法和 32 层嵌套。可以设置更低的值，更高的配置仍受这些上限约束。循环引用、未知类型、越界引用和依赖非可移植子类型的可移植声明都会被拒绝。

生成器支持常用标量、枚举、可空值、已知集合、字符串键字典、生成的 DTO 和可验证布局的 SharpPack 对象。具体 JSON 表示取决于 `Schema.Types`，例如枚举使用底层整数，`Bytes` 使用 Base64 字符串。字段名区分大小写。声明同名重载、递归类型、无法描述的自定义 Codec、联合类型或 `UnsafeBlit` 时，检查生成器的 `SHARPLINK067` 诊断。动态调用会进行 JSON 转码并分配结果缓冲区，固定契约的高频调用可以继续使用生成代理。

| 现象 | 检查项 |
| --- | --- |
| `Unimplemented` | 查询时检查服务端是否启用自省。调用时检查方法名和大小写 |
| `AuthenticationRejected`、`AuthenticationExpired`、`AuthorizationDenied` | 检查握手凭据、身份上下文、有效期和查询授权函数 |
| `NotFound` | 检查契约是否已注册、可发现、在允许列表内且仍接受调用 |
| `InvalidArgument` | 检查短名是否有歧义、方法形态、缺失字段和流参数名 |
| `ResourceExhausted` | 检查目录数量、文档大小和调用资源上限 |
| `Unavailable`、`FailedPrecondition` | 检查连接状态及服务是否在查询或绑定期间换代。重新发现前先判断业务调用能否安全重试 |

更完整的消息流和取消规则见 [调用与流](calls-and-streaming.md)。需要把契约保存为源码并在本地生成代理时，参阅 [CLI 指南](cli.md)。
