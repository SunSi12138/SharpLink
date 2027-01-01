# 契约与序列化

## 调用形态

4.0 的生成器从接口签名识别调用形态。使用 `SharpLink.Sdk` 定义契约，代理和服务端 Stub 使用同一套方法描述。普通契约无需导入 `SharpLink.Abstractions.Generated`。

| 形态 | 签名或标记 |
| --- | --- |
| Unary | 返回 `ValueTask<T>`、`Task<T>`、`ValueTask` 或 `Task` |
| OneWay | 使用 `[Oneway]`，本地成功只表示框架已接受请求，业务完成没有回执 |
| ClientStreaming | 一个或多个 `IAsyncEnumerable<T>` 参数，返回单次结果 |
| ServerStreaming | 返回 `IAsyncEnumerable<T>`，无客户端输入流 |
| DuplexStreaming | 同时具有输入流和输出流 |

多个输入流按参数顺序获得独立的流编号，共享连接级接收窗口。等待结果和提前结束枚举的规则见[调用、流式与取消](calls-and-streaming.md)。[Peer RPC](peer-rpc.md) 的反向服务也使用生成契约。

生成器会展开继承的方法。冲突签名、开放泛型、指针或 ref-like 参数以及无法构造的服务或 DTO 会产生编译诊断。

## 绑定和兼容性

普通调用使用 `client.GetProxy<TContract>()`。默认情况下，客户端会在握手时声明可用的静态契约。未提前取得路由时，普通代理可在第一次调用时绑定。需要启动时明确检查依赖的应用可选择以下配置。

- `RegisterContract<TContract>()` 声明可选契约。调用显式声明 API 后，握手按声明列表申请绑定。
- `RequireContract<TContract>()` 要求每条连接在就绪前绑定成功。缺少服务或签名不兼容时，建连会以 `FailedPrecondition` 失败。
- `DisableImplicitContractBinding()` 关闭隐式声明，保留显式声明。受握手容量限制而放不下的声明通过后续绑定处理。
- `client.CreateProxy<TContract>(options)` 返回代理句柄。需要显式准备时可设置 `RpcProxyOptions.RequireExplicitPreparation` 并调用句柄的 `PrepareAsync`。该选项不会撤销同一注册已共享的绑定。

兼容性检查分三步。

1. 本地清单验证生成代码与运行时的 ABI。4.0 使用 API 6 和 Protocol 3，旧程序集需要重新生成并编译。升级方法见[生成器架构](architecture-generator.md)。
2. 远端绑定校验契约和方法。最终 `CodecHash` 参与方法签名和 `RpcAssemblyHash` 的计算。带方法声明时，服务端逐项核对方法 ID 和签名哈希，因此服务端可增加客户端没有声明的方法。零签名哈希不能绕过程序集指纹校验。不携带方法列表的普通绑定要求服务端接受该指纹。
3. 绑定成功后，每个方法在当前物理会话上获得 8 字节 `RpcRouteId`。低 24 位为槽位，高 40 位为代次。重连、解绑或代次切换后使用新绑定返回的路由，不能把路由值当成跨会话的契约标识。详见 [Protocol v3](protocol-v3.md)。

## 生成和读取 Schema

为允许发现的接口同时添加 `[RpcContract]` 和 `[SharpLinkDiscoverable]`。契约项目只需引用 `SharpLink.Sdk`。标记特性和读取原始 UTF-8 文档的 `SharpLinkGeneratedSchemas` 都在 `SharpLink.Abstractions` 中。

以下示例还要解码文档，因此读取方需要引用 `SharpLink.Schema` 包并导入同名命名空间。使用 `SharpLinkContractSchema`、类型和方法描述符、枚举成员或校验选项的代码也应从该命名空间引用这些模型。

```csharp
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Schema;
using SharpLink.Sdk;

[RpcContract, SharpLinkDiscoverable(Version = "1")]
public interface IProducts : IService
{
    ValueTask<string?> FindAsync(int id, CancellationToken cancellationToken);
}

public static class ProductSchema
{
    public static SharpLinkContractSchema Read()
    {
        var bytes = SharpLinkGeneratedSchemas.Get<IProducts>();
        if (bytes.IsEmpty)
            throw new System.InvalidOperationException("缺少 IProducts 的生成文档。");
        return SharpLinkSchemaCodec.Decode(bytes);
    }
}
```

`Version` 是应用提供的标签。文档记录方法形态、参数、返回值、字段编号、可空性和编解码布局。未标记或未注册的契约查询结果为空。标记后如有同名重载、递归类型图或无法验证布局的自定义 Codec，生成器会报告 `SHARPLINK067`。默认解码上限包括 256 KiB 文档、512 个类型、256 个方法和 32 层嵌套。

启用自省时，若必填成员的使用点与生成的 Codec 对空值的处理冲突，生成器会报告警告 `SHARPLINK069`，并跳过该契约的整份 Schema。其他契约仍可发布，原生代理和 Codec 仍按原规则生成。将警告视为错误的项目可以在迁移期间将 `SHARPLINK069` 加入 `WarningsNotAsErrors`。关闭警告也不会生成冲突文档。

例如，`Box<T>` 声明 `[RpcRequired] public T Value { get; set; }` 或 `public required T Value { get; set; }`，同时使用 `Box<string>` 和 `Box<string?>` 时，两个使用点对 `null` 的要求相反。它们在 CLR 中共享同一个 Codec，必填成员的拒空规则又属于 Codec 哈希。请拆分为两个 DTO，分别声明必填的 `string Value` 和 `string? Value`，并按契约变更发布。如果两处都应允许显式传入 `null`，可统一声明必填的 `T? Value`。必填仍要求字段出现。非必填成员或拒空规则一致的使用点不受此警告影响。

远程发现默认关闭。服务端需先配置认证并注册服务，再显式允许查询。例如，可以在构建服务端之前设置以下规则。

```csharp
serverBuilder.EnableSchemaIntrospection(options =>
{
    options.Allow<IProducts>();
    options.Authorize = static identity => identity.HasScope("schema.read");
});
```

每次查询都校验身份有效期和授权条件。`Allow<TContract>()` 匹配确切类型，`Allow(long contractId)` 跟随该契约当前注册的代次。客户端可用 `ListSchemasAsync` 和 `GetSchemaAsync` 查询。存在多条就绪连接时需提供 `SharpLinkVersionConnection`。读取文档的权限和调用业务方法的权限分别检查。

## 原生 Codec

内置 Codec 覆盖常用 primitive、enum、string、时间/标识类型、数组、List、Memory、nullable、tuple、受支持不可变集合和由 `[RpcSerializable]`/`[RpcMember]` 描述的 DTO。编码有明确 null 标记、长度上限和完整消费检查；尾随字节、非法 UTF-16LE 字节长度、非规范整数或 required/nullability 违反会作为 `DataLoss`。

其中一小组类型属于 **Framework wire primitive**：SharpLink 直接定义并拥有其固定 wire semantic，因此它们不是可配置 Codec policy surface。当前包括 primitive numerics、`bool`、`char`、`string`、`Guid`、SharpLink 明确定义固定 wire semantic 的时间/标识 scalar、enum，以及作为 protocol bytes primitive 的 `byte[]`。这些类型不能通过 `RpcCodec`、`RpcCodecAdapter` 或 `RpcCodecRoute` 重绑定。

普通 `T[]`（`byte[]` 除外）、`List<T>`、`Dictionary<K,V>`、Tuple/ValueTuple、DTO/record 和普通 user struct/class 不属于 Framework wire primitive。它们即使默认实现使用 generated/native/blit fast path，也仍然是 configurable payload type。换言之：**fast path != primitive != policy immutability**。

4.0 延续了 [3.0 引入的 UnsafeBlit 规则](unsafe-blit-3.0-migration.md)。生成工厂携带 ABI 要求，所属清单使用冻结的 Codec 图验证这些要求。缺少生成或显式绑定的 unmanaged 类型即使在未裁剪的 JIT 上也不会自动回退到反射。独立序列化可以直接使用应用持有的 `IRpcCodec<T>`。

UnsafeBlit 仍直接发送 managed representation，包括 padding；它不是 canonical field-wise 编码。机密边界应使用 field-wise/non-raw 自定义 Codec/Adapter，不能把普通 `new`/`default` 当作 padding sanitizer。见 [padding 安全评估](unsafe-blit-padding-security.md) 和 [ABI 兼容性](codec-compatibility.md)。

生成 factory 路径在 ProjectReference/PackageReference 的 JIT、`TrimMode=full`、`TrimMode=partial` 和 NativeAOT 中一致；不依赖 package feature switch、linker substitution 或 trim-warning suppression，也不全局修改 Runtime 的 `IsTrimmable`。这不改变 mobile `TrimMode=copy` 的库级策略。

DTO 演进规则：

- 字段 id 是 wire identity；发布后不要重用或改变含义。
- 带标签的原生 DTO 解码器能跳过未知字段。新增可选字段仍可能改变 `CodecHash`，发布前要验证实际方法签名能否绑定。
- `[RpcRequired]` 和 C# `required` 要求带标签的字段出现。可空注解决定出现时能否显式为 `null`。例如必填的 `string?` 可以传 `null`，可选的 `string` 在原生解码时允许缺席，但 RPC 传入该字段时必须提供字符串，空串也有效。
- 生成的代理和服务存根按契约使用点检查字段。直接通过 `GetCodec<T>()` 获取的 CLR 编解码器没有调用位置，仍会拒绝必填非空字段的空值，但不会替可选字段推断泛型实参的可空性。解释器和 Emit 的当前输入格式要求提供完整字段列表。
- required、nullable、wire type 或嵌套 schema 变化可能不兼容。
- 可空引用注解保留在相应的参数、响应和 DTO 成员上。例如 `Dictionary<string, string?>?` 允许字典本身和其中的值为空。它和 `Dictionary<string, string>` 使用同一个 CLR 类型的 Codec 注册。
- 使用空集合时按内容判断，不要依赖每次解码都创建新数组。详见[生成的空集合解码](generated-empty-collections.md)。

### 跨时区传递日期和时间

跨语言契约可显式选用 [`PortableTimestamp` 和 `PortableUuid`](portable-scalars.md)，分别按 UTC ticks 和 RFC 4122 网络序传输。

内置 `DateTime` 编解码保留 `Ticks` 和 `Kind`，标量、可空值与集合元素遵循相同规则。
例如，东京发送的 `09:00 Local` 在 UTC 主机上读出仍是 `09:00 Local`，而不是 `00:00 UTC`。
`Unspecified` 不指定时区。要让两端表示同一时刻，请在发送前转换为 UTC；若还要保留偏移量，请使用 `DateTimeOffset`。

修改时间编解码时，在装有 UTC 和东京时区数据的 Linux 主机上从仓库根目录运行：

```sh
dotnet build test/SharpLink.UnitTests -c Release
python3 eng/validate-codec-semantics.py --mode regression
```

该命令在独立进程中检查跨时区往返，包括接近 `DateTime.MaxValue` 的本地时间。
同时记录的 `DateTimeOffset` 分段解码耗时不作为性能门槛。需要单独比较集合解码实现时，可在同一次构建后运行
`python3 eng/validate-datetimeoffset-performance.py`。

## 自定义 Codec

Generated RPC 的 Codec 由 Contract assembly 在编译期拥有并冻结。对非 Framework wire primitive 的闭合 CLR 类型，手写 `IRpcCodec<T>` 只通过 `RpcCodec` 精确绑定。Opaque custom Codec 必须用 `[RpcCodecSemanticIdentity(high, low)]` 声明其 wire semantic identity；最终 `CodecHash` 将这份显式 identity 纳入方法、契约与 `RpcAssemblyHash`。只要编码含义或兼容性发生变化，就必须 bump semantic identity：

```csharp
[assembly: RpcCodec(typeof(MyType), typeof(MyTypeCodec))]

[RpcCodecSemanticIdentity(0x0123456789ABCDEF, 0xFEDCBA9876543210)]
public sealed class MyTypeCodec : IRpcCodec<MyType>
{
    // ...
}
```

`RpcCodecAdapter` 只用于精确选择一个已注册的 `IRpcCodecAdapter`；`RpcCodecRoute` 只用于按 `Managed` / `Unmanaged` scope 批量选择 Adapter。不存在另一条通过 `RpcCodecAdapter(... WireFormatId = ...)` 绑定手写 `IRpcCodec<T>` 的 Direct API。

`IRpcCodec<T>` 必须完整写出一个值，并从完整 payload 解码。对端输入不合法时抛出带具体 code 的 `SharpLinkException`，通常是 `DataLoss`；不要把协议输入错误包装成 `Internal`。Codec 不能保留框架提供的输入序列或输出 writer。

同一 Contract assembly 内的所有 `[RpcContract]` 对相同闭合类型 `T` 共享同一份最终 Codec binding；不同 Contract assembly 可以为同一个 configurable `T` 选择不同 Codec。批量路由使用 assembly 级 `RpcCodecRoute`，scope 只有 `Managed`、`Unmanaged` 与它们的组合 `All`；不存在 `Native` route。Framework wire primitives 永远不参与 routing。

如果确实需要为 `int`、`string`、enum 等 Framework wire primitive 定义不同 wire representation，应创建 user-defined wrapper struct/class，并为 wrapper 配置 Codec。这样 final graph 仍保持每个 closed `T` 唯一，同时不会把所有 framework primitive 暴露成 configurable policy surface。

从早期版本迁移时，将 `UseSerializer`、`AddCodec<T>` 或 `UseCodecResolver` 中的 RPC 编码策略移到契约程序集的编译期声明中。

## 5.0 的物理布局

生成器与 Schema 组件在编译时共享 [SchemaTypeKind](../src/SharpLink.Shared/SchemaTypeKind.cs)。通过 `WireShape.Get(schema, index)` 获取节点的布局编号、实际标量宽度、可空槽、集合分帧方式和最小项大小。布局编号按 Schema 格式与种类区分，完整类型的兼容性还取决于闭合子图和方法签名。参数、字段和流元素的可空性分别记录。对非可移植类型，`SharpLinkPortableWireProfile.ValidateMethod` 会指出完整路径，例如 `Put.streams[second].element.Code`。

解释器与 Emit 共用可空槽和集合计算。SharpPack 的可空 Int32 值 7 占用 `01 00 00 00 07 00 00 00`，内建布局为 `01 07 00 00 00`。无值时，SharpPack 和内建定宽槽全部清零，生成布局仅保留缺席标记。两种动态执行方式都会拒绝非零填充。每次转换最多展开 1,048,576 个集合项，嵌套数组、映射和独立分帧共享同一计数。映射键按原文比较，重复键或空引用均拒绝。

静态生成的编解码器和内建集合编解码器也执行同一限额。根值的一次读写共用一个计数器，涵盖 DTO 的各字段和同一请求的各参数。每个映射键值对计一项，内建的 `byte[]` 按字节串处理。举例来说，`int[][]` 的两行各有 524,287 项时，连同外层的两项恰好达到上限。两行各增加一项后，读写均返回 `ResourceExhausted`。新的根调用会重新计数，即使前一次读写失败也不受影响。

[生成代码的预算接口](../src/SharpLink.Abstractions/RpcGeneratedCollectionBudget.cs)放在 `SharpLink.Abstractions.Generated`，让不同程序集的编解码器能按引用传递同一个计数器。它是 Generated API 7 的可选能力，原有 `IRpcCodec<T>`、清单签名和线格式保持不变。要让整个生成图共享限额，须使用同一版 5.0 SDK 重新生成所有相关程序集。未实现该能力的手写编解码器和适配器自行负责其内部的集合限额。

可运行向量见 [静态集合边界测试](../test/SharpLink.IntegrationTests/GeneratedCollectionBudgetTests.cs)、[WireShapeV5Tests](../test/SharpLink.UnitTests/Protocol/WireShapeV5Tests.cs) 和 [Emit 字节测试](../test/SharpLink.IntegrationTests/DynamicClientEmitV5Codecs.cs)。测试输出记录目标框架、操作系统、进程架构和 Schema 版本。跨平台验证须保留每个实际运行目标的结果。

## Codec Adapter 与 SharpPack

`IRpcCodecAdapter` 用于由 Generator 生成闭合工厂，再由 Runtime Context 创建隔离 scope。用于 generated RPC 的 Adapter 实现必须声明 `[RpcCodecSemanticIdentity(high, low)]`。对一个闭合目标类型 `T`，最终 Adapter `CodecHash` 把这份显式的 Adapter semantic identity 与 `T` 的 canonical type identity 组合成一个 **opaque compatibility boundary**；通用 Adapter 路由不会遍历 `T` 的字段、属性或 DTO member graph 去猜测第三方 serializer 的 wire schema。

因此，仅修改 Adapter 目标类型的 CLR 成员不会自动改变该 Adapter 的 `CodecHash`。当 Adapter 的实际编码、解码、schema evolution 规则或任何会改变 wire compatibility 的行为发生变化时，Adapter 作者必须显式 bump `[RpcCodecSemanticIdentity]`。反过来，保留同一 semantic identity 就是在声明这些 closed Adapter Codec 仍然 wire-compatible。不同目标类型即使使用同一个 Adapter，也会因为 canonical target type identity 不同而得到不同的 closed `CodecHash`。

`AdapterId` 继续负责 Adapter 注册/选择和 Runtime scope ownership；它不是目标成员图的替代 schema hash。不要在通用 Runtime Adapter 层通过反射目标类型布局或字段集合来推导 Adapter wire identity，因为 Adapter 可以忽略、重命名、转换或以完全不同的 schema 编码这些成员。

官方复杂对象图扩展是 `SharpLink.Serializer.SharpPack`。用 `[RpcCodecAdapter(typeof(SharpLink.Serializer.SharpPack.SharpPackRpcCodecAdapter))]` 或 `RpcCodecRoute` 把类型交给 SharpPack。SharpLink 的 SharpPack 编译期集成只处理最终绑定确实属于该 Adapter 的闭合 wire-reachable 类型：已有 SharpPack formatter 时直接复用；可安全构造的外部 managed metadata 类型会生成独立的 strongly-typed `SharpPackFormatter<T>` sidecar；无法确定性支持的 shape 会产生 `SLSP0001` 编译错误，而不是等到第一次 RPC 再退化成 formatter-resolution `DataLoss`。

Generated sidecar 不修改第三方类型，也不要求第三方类型是 `partial`。它只负责外部对象的 object/member envelope 与构造/赋值，嵌套值继续通过 SharpPack 的 typed `WriteValue<T>` / `ReadValue<T>` 路径处理。生成的 formatter 集合在 manifest-owned Adapter Scope 建立 Codec 之前注册到 `SharpPackSerializerContextBuilder`，随后 `Build()` 为不可变 Context；每个 Runtime Context × Manifest × AdapterId 仍拥有独立 formatter graph，不使用进程级 mutable registry、endpoint-local 注册或 per-call 注册。

这项 sidecar 支持不改变 unmanaged 表示安全语义。外部 unmanaged struct 若已经走 SharpPack 的 unmanaged/raw-copy formatter，仍复用该路径，不会自动变成 field-wise sidecar；因此把 unmanaged payload 路由到 SharpPack 本身不等价于 padding canonicalization。若需要 field-wise/non-raw 表示，应显式选择相应 Codec/Adapter 或包装类型。

动态模块排空后，Codec、Adapter scope 和 collectible ALC 才能一起释放。

## 协商压缩

压缩公开模型分成四层，分别承担不同职责：

- **Capability**：`SharpLinkCompressionOptions.Providers` / wire profile，只表示握手时可协商的 wire 能力。它不保存 Request/Response threshold，也不决定运行时是否发送压缩 payload。
- **RequestPolicy**：Client 本地 outbound Request 与 Client -> Server `StreamData` 的发送策略，通过 `UseRequestCompressionPolicy` 设置初值，运行中通过 `UpdateRequestCompressionPolicy` 原子替换完整 snapshot。
- **ResponsePolicy**：Server 本地 outbound Response 与 Server -> Client `StreamData` 的发送策略，通过 `UseResponseCompressionPolicy` 设置初值，运行中通过 `UpdateResponseCompressionPolicy` 原子替换完整 snapshot。
- **ResponsePreference**：Client 对 Server response direction 的远端偏好，通过 `SetResponseCompressionPreferenceAsync` 发布并等待当前固定 Ready cohort 收敛；它不是 Server 本地 ResponsePolicy。

Provider registration 与 directional initial policy 独立配置。例如：

```csharp
clientBuilder
    .UseRuntime(options =>
    {
        options.Compression.Providers.Add(myCompressionProvider);
    })
    .UseRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
    {
        Enabled = true,
        MinimumPayloadBytes = 2048,
        MinimumSavingsBytes = 96,
        MinimumSavingsRatio = 0.08
    });

serverBuilder
    .UseRuntime(options =>
    {
        options.Compression.Providers.Add(myCompressionProvider);
    })
    .UseResponseCompressionPolicy(new SharpLinkCompressionSendPolicy
    {
        Enabled = true,
        MinimumPayloadBytes = 2048,
        MinimumSavingsBytes = 96,
        MinimumSavingsRatio = 0.08
    });
```

运行中替换本地方向策略不会重新协商 provider，也不会枚举会话。后续业务消息在决定是否压缩时读取当前策略快照。4.0 的更新接口返回 `SharpLinkRuntimeConfigurationUpdateResult`，预期拒绝按 `FailureCode` 处理，参数错误和取消仍可抛出异常。

```csharp
var request = client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
{
    Enabled = false
});

if (!request.Succeeded)
    Console.Error.WriteLine(request.FailureCode);

var response = server.UpdateResponseCompressionPolicy(new SharpLinkCompressionSendPolicy
{
    Enabled = false
});
if (!response.Succeeded)
    Console.Error.WriteLine(response.FailureCode);
```

`SetResponseCompressionPreferenceAsync` 是远端收敛 API：

```csharp
var preference = await client.SetResponseCompressionPreferenceAsync(false, cancellationToken);
if (!preference.Succeeded)
    Console.Error.WriteLine(preference.FailureCode);
```

调用会先发布 Client-instance desired `(Generation, AllowResponseCompression)`，再捕获当时所有 Ready 且实际协商出 Compression binding 的 session 作为固定 cohort，并等待这些 session 的累计 ACK 达到该 generation。等待期间关闭的 session 会确定性退出本次 cohort；之后新建或 reconnect 的 session 从 handshake 继承最新 desired preference，但不会加入已经开始的等待。`cancellationToken` 只取消当前调用方的 convergence wait，不回滚已经发布的 desired state。

只有双方 wire profile 完全匹配才会产生 Compression binding；单边配置或无交集会安全退回原始帧，也不会创建远端 ResponsePreference control state。本地 Request/Response `Enabled = false` 不影响 provider advertisement，也不影响已协商 compressed inbound payload 的解压。

压缩只覆盖业务 payload，8 字节方法路由前缀保持可解析。发送端先序列化业务 payload，再按当前方向 policy 判断 `Enabled`、最小 payload、绝对节省和比例节省阈值；所有条件都满足才发送压缩结果。解压输出仍受协商后的最大 frame payload 限制。

运行证据：`demo/Compression` 使用应用自定义 provider、相同 wire profile 的不同 encode-only tuning 完成双向压缩并统计 provider 调用；Core 本身不携带具体算法。