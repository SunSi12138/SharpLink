# 在 JIT 宿主中使用本地生成的 DTO

`SharpLink.DynamicClient.Emit` 适用于已发现一个契约、准备在同一宿主中高频重复调用的场景。构造客户端时会生成一批可回收的本地类型与读写委托。调用期间直接读写原生二进制载荷，省去 JSON 转换。首次构造和首次调用都有成本，请按契约版本复用实例。

需要小端序、支持动态代码编译的完整 .NET JIT 宿主。构造函数和工厂方法均标有 `RequiresDynamicCode` 和 `RequiresUnreferencedCode`。NativeAOT、裁剪发布请使用[解释型动态客户端](schema-dynamic-client.md)。该客户端及其依赖均无需引用 Emit 包。

```sh
dotnet add package SharpLink.DynamicClient.Emit --version 5.0.0
```

## 从现有连接调用

服务端先按[发现配置](schema-dynamic-client.md)启用认证、授权与契约白名单。客户端使用发布者的程序集指纹和已验证的方法表绑定当前会话。

以下示例假定已连接的 `client` 可见 `IJsonGateway.AddAsync(int left, int right)`。完整服务和连接过程见[原生 TCP 集成测试](../test/SharpLink.IntegrationTests/DynamicClientEmitTests.cs)。

```csharp
using System.Linq;
using SharpLink.Abstractions;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

static async Task<int> AddAsync(ISharpLinkClient client, CancellationToken ct)
{
    var view = await SharpLinkDynamicClient.CreateAsync(client, "IJsonGateway", ct);
    var add = view.Schema.Methods.Single(m => m.Name == "AddAsync");
    using var emit = new SharpLinkEmitClient(view);
    var arguments = emit.Create(add.RequestTypeIndex, 19, 23);
    var result = await emit.InvokeAsync(add.Name, arguments, cancellationToken: ct);
    return (int)result!;
}
```

生产代码可将发现、选方法和构造客户端移到循环外。多个并发调用可共用一个客户端。参数按 Schema 字段的 `Slot` 顺序填写，编码器会自动处理内联参数和带长度前缀的参数顺序。没有业务参数时省略 `arguments`。单向调用和没有业务返回值的调用均返回 `null`。

嵌套对象先按字段的 `TypeIndex` 调用同一实例的 `Create`，再传给外层。组合结果实现 `System.Runtime.CompilerServices.ITuple`，可按位置读取。数组按引用借用，直到调用完成前请保持内容不变。需要直接读写一个完整值时，`GetCodec(typeIndex)` 返回缓存的 `IRpcCodec<object?>`，它拒绝截断数据和多余尾字节。

## 支持的线格式

| Schema 类型 | 本地值 |
|---|---|
| Bool、8/16/32/64 位有符号和无符号整数、Float32、Float64 | 对应的 CLR 基元类型，浮点数必须为有限值 |
| Enum | 精确匹配其底层整数类型 |
| Timestamp、Uuid | `PortableTimestamp`、`PortableUuid` |
| String、GeneratedString、Bytes | `string`、`byte[]` |
| Array、GeneratedArray | 元素类型匹配的数组 |
| Map、GeneratedMap | `Dictionary<string,T>`，键按原文比较，生成布局分别为键和值分帧 |
| Nullable、BuiltInNullable、GeneratedNullable | 可空标量或当前计划的 DTO，按 Schema 选择存在位和填充 |
| DotNetGuid、DotNetDateTime | `Guid`、`DateTime`，保留 CLR 字节顺序和 Kind |
| Struct、GeneratedStruct、GeneratedClass、Arguments | 本地只读 DTO，按槽位访问 |

对于生成的 `System.Collections.Immutable.ImmutableArray<T>`，Emit 继续用数组传递元素。在该类型的槽位，`null` 表示 `default(ImmutableArray<T>)`，零长度数组表示 `ImmutableArray<T>.Empty`。单参数调用可用 `emit.Create(requestTypeIndex, (object?)null)` 传入默认值。结果为 `null` 时，可根据方法声明区分默认值和无业务返回值。已有非空数组参数和结果无需修改。带有外层可空标记时，`null` 表示无值，`new EmitImmutableArray(null)` 表示默认数组，`new EmitImmutableArray(Array.Empty<int>())` 表示空数组，`new EmitImmutableArray(new[] { 7 })` 表示含元素的数组。

## 提前选择后端和调用双工方法

`Interpreted` 只接受 UTF-8 JSON 或 JsonNode。`EmitRequired` 在编译前检查所选方法的参数、结果和流项，无法生成时报告路径。`PreferEmit` 逐方法检查，未传入提供者时使用解释器。先读取 `Backend`、`ValueShape` 和 `Reason`，再准备数据。以下示例假定服务声明了接受两路输入和一个整数偏移量的 `JoinAsync`。

```csharp
using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider(), "JoinAsync");
var join = plan.BindMethod("JoinAsync");
var inputs = new Dictionary<string, IAsyncEnumerable<object?>>
{
    ["left"] = Left(ct),
    ["right"] = Right(ct)
};
await foreach (var row in join.InvokeDuplexAsync(join.CreateArguments(5), inputs, ct))
    Console.WriteLine(row);
```

输入名称区分大小写，每个声明的流都要提供一次。输出仅可枚举一次。释放计划后，已开始的调用继续持有编解码器，直到最后一个读者和生产者退出。执行异常不会导致切换后端或重新发送。

## 同一契约中只为部分方法生成代码

本例改用 [SchemaModes 的 IStore](../samples/SchemaModes/Contract.cs)，假设 `client` 已连接并获准读取该契约。只为 `TinyAsync` 生成代码。`TinyAsync` 接收一个 `TinyDto`，先按字段类型下标创建 DTO，再把它放进方法的参数向量。`ProductAsync` 返回的商品信息含字典和可空库存，直接用解释型客户端读取 JSON。

```csharp
using System.Linq;
using System.Runtime.CompilerServices;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

var store = await SharpLinkDynamicClient.CreateAsync(client, "SchemaModes.IStore", ct);
var tiny = store.Schema.Methods.Single(m => m.Name == "TinyAsync");
using var selected = SharpLinkEmitClient.ForMethods(store, tiny.Name);
var request = store.Schema.Types[tiny.RequestTypeIndex];
var value = selected.Create(request.Fields!.Single().TypeIndex, 19, 23, 100L);
var arguments = selected.Create(tiny.RequestTypeIndex, value);
var reply = (ITuple)(await selected.InvokeAsync(tiny.Name, arguments, cancellationToken: ct))!;
Console.WriteLine($"{reply[0]}, {reply[1]}, {reply[2]}"); // 19, 23, 101

byte[] productJson = await store.InvokeAsync("ProductAsync", cancellationToken: ct);
Console.WriteLine(System.Text.Encoding.UTF8.GetString(productJson));
```

方法名区分大小写，必须非空且不重复。工厂保留完整 Schema 的验证、资源限制、方法身份和类型下标。仅为所选方法的参数、输入流项和响应生成代码，嵌套字段与集合元素也必须在白名单内。未选中的方法即使参数和响应类型完全相同也会在发送前被拒绝。只供其他方法使用的类型不能通过 `Create` 或 `GetCodec` 访问。调用不会自动切换实现或重试。

[同一服务的完整示例](../samples/SchemaModes/README.md)演示了嵌套 DTO、列表、字典、可空库存和二进制载荷。

以下两个反例沿用开头 `IJsonGateway` 示例中的变量，分别执行时均在发出调用前被拒绝。

```csharp
// AddAsync 的第二个参数要求 Int32，传入 Int64 会得到 InvalidArgument。
emit.Create(add.RequestTypeIndex, 19, 23L);

// 即使 Schema 相同，另一个实例也不会接收这个实例生成的参数对象。
using var other = new SharpLinkEmitClient(view);
await other.InvokeAsync(add.Name, arguments, cancellationToken: ct);
```

## Node 输出流的截止时间与释放

静态代理、解释器和 Emit 都在创建服务端流或双工流时确定截止时间。取得枚举器只会占用唯一的读者名额，首次调用 `MoveNextAsync()` 才会启动 RPC。如果等待枚举期间预算已耗尽，首次读取返回 `DeadlineExceeded`，服务端不会收到请求。

释放 `DynamicExecutionPlan` 后，尚未开始读取的流会在首次读取时抛出 `ObjectDisposedException`。已开始的流可以继续读取。双工输入失败时，已经交付的前缀仍有效，下一次读取报告错误，其他输入收到取消信号。参见[命名管道回归用例](../test/SharpLink.IntegrationTests/NodeV5DynamicOutputTests.cs)。

## 生成与回收边界

- 仅接受 `SharpLinkDynamicClient` 已验证的不可变 Schema。沿用原始连接的契约指纹、路由绑定、元数据和取消策略。连接切换后仍要核对契约所有者。
- 契约描述按数据处理。生成器只选择本地预定义的代码模板、标量和方法。CLR 名称来自本地序号。对端的字符串、程序集名和字节载荷均不会用来加载程序集或执行代码。
- 在默认 Schema 限制（256 KiB、512 个类型、256 个方法、32 层深度）之上，每个对象或参数向量最多 128 个槽，所选子图最多 1024 个槽。单个值中所有嵌套数组和字典累计最多 1,048,576 项。单个字符串或字节序列的编码内容最多为 64 MiB 减 4 字节。缓存只属于此实例，没有跨契约的全局类型缓存。
- 契约更新时，获取新描述并构造新实例。旧请求结束后调用 `Dispose()`，释放所有旧 DTO、类型、编解码器和包含它们的数组。旧加载上下文由 GC 异步回收。`Dispose()` 不会关闭原始连接，也不会强制触发 GC。
