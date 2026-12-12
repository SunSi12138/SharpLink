# 契约与序列化

## 调用形态

Generator 根据签名生成五类调用：Unary、OneWay、ClientStreaming、ServerStreaming、DuplexStreaming。一个方法可以有多个客户端流参数；每个流在请求内有独立 stream id，共享连接级接收窗口。

- 普通响应：推荐 `ValueTask<T>`，也支持 `Task<T>`。
- 无返回业务值：推荐 `ValueTask`，也支持 `Task`。见[等待与共享一次调用的结果](calls-and-streaming.md#等待与共享一次调用的结果)。
- OneWay：标注 `[Oneway]`；本地成功只表示请求已被框架接受，不表示服务端业务完成。
- 客户端流：一个或多个 `IAsyncEnumerable<T>` 参数。
- 服务端流：返回 `IAsyncEnumerable<T>`。

契约继承会被完整展开。冲突签名、非法泛型、指针/ref-like 类型、无法构造的服务或 DTO 会产生 `SHARPLINKxxx` 编译诊断，而不是运行时失败。

## 原生 Codec

内置 Codec 覆盖常用 primitive、enum、string、时间/标识类型、数组、List、Memory、nullable、tuple、受支持不可变集合和由 `[RpcSerializable]`/`[RpcMember]` 描述的 DTO。编码有明确 null 标记、长度上限和完整消费检查；尾随字节、非法 UTF-16LE 字节长度、非规范整数或 required/nullability 违反会作为 `DataLoss`。

其中一小组类型属于 **Framework wire primitive**：SharpLink 直接定义并拥有其固定 wire semantic，因此它们不是可配置 Codec policy surface。当前包括 primitive numerics、`bool`、`char`、`string`、`Guid`、SharpLink 明确定义固定 wire semantic 的时间/标识 scalar、enum，以及作为 protocol bytes primitive 的 `byte[]`。这些类型不能通过 `RpcCodec`、`RpcCodecAdapter` 或 `RpcCodecRoute` 重绑定。

普通 `T[]`（`byte[]` 除外）、`List<T>`、`Dictionary<K,V>`、Tuple/ValueTuple、DTO/record 和普通 user struct/class 不属于 Framework wire primitive。它们即使默认实现使用 generated/native/blit fast path，也仍然是 configurable payload type。换言之：**fast path != primitive != policy immutability**。

3.0 中，生成的 UnsafeBlit factory 直接携带 ABI requirement，并由所属 manifest 的冻结 Codec graph 验证。缺少生成或显式 Codec 的任意 unmanaged 类型不再自动回退到反射，包括未裁剪 JIT。3.0 已移除独立 RuntimeContext 的 `AddCodec<T>` / `UseCodecResolver`；生成 RPC 的编码策略通过编译期 `RpcCodec`/Adapter 绑定。独立序列化可直接使用应用持有的 `IRpcCodec<T>`。详细迁移见 [3.0 UnsafeBlit migration](unsafe-blit-3.0-migration.md)。

UnsafeBlit 仍直接发送 managed representation，包括 padding；它不是 canonical field-wise 编码。机密边界应使用 field-wise/non-raw 自定义 Codec/Adapter，不能把普通 `new`/`default` 当作 padding sanitizer。见 [padding 安全评估](unsafe-blit-padding-security.md) 和 [ABI 兼容性](codec-compatibility.md)。

生成 factory 路径在 ProjectReference/PackageReference 的 JIT、`TrimMode=full`、`TrimMode=partial` 和 NativeAOT 中一致；不依赖 package feature switch、linker substitution 或 trim-warning suppression，也不全局修改 Runtime 的 `IsTrimmable`。这不改变 mobile `TrimMode=copy` 的库级策略。

DTO 演进规则：

- 字段 id 是 wire identity；发布后不要重用或改变含义。
- 新增可选字段通常兼容；删除字段前确认所有对端已停止发送。
- required、nullable、wire type 或嵌套 schema 变化可能不兼容。
- 当前 Phase 1 identity 模型由最终 Codec graph 上的 fixed-width `CodecHash`、方法/契约 hash 与 `RpcAssemblyHash` 组成；dispatch route ID 只负责路由，不承担 wire compatibility identity。远端 assembly hash 发布与 bind-time exact equality 仍属于 #396 后续阶段。

### 跨时区传递日期和时间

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

3.0 不再提供 Server `UseSerializer(Func<Type, IRpcCodec?>)`。生成式 RPC 的 Codec 必须在编译期通过 `[RpcCodec]` / Adapter/Route 绑定，不再存在 endpoint runtime resolver。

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

运行中替换本地方向策略不会重新协商 provider，也不会枚举 session；每条后续 outbound business message 在 compression decision point 只读取一次当前 immutable policy snapshot：

```csharp
client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
{
    Enabled = false
});

server.UpdateResponseCompressionPolicy(new SharpLinkCompressionSendPolicy
{
    Enabled = false
});
```

`SetResponseCompressionPreferenceAsync` 是远端收敛 API：

```csharp
await client.SetResponseCompressionPreferenceAsync(false, cancellationToken);
```

调用会先发布 Client-instance desired `(Generation, AllowResponseCompression)`，再捕获当时所有 Ready 且实际协商出 Compression binding 的 session 作为固定 cohort，并等待这些 session 的累计 ACK 达到该 generation。等待期间关闭的 session 会确定性退出本次 cohort；之后新建或 reconnect 的 session 从 handshake 继承最新 desired preference，但不会加入已经开始的等待。`cancellationToken` 只取消当前调用方的 convergence wait，不回滚已经发布的 desired state。

只有双方 wire profile 完全匹配才会产生 Compression binding；单边配置或无交集会安全退回原始帧，也不会创建远端 ResponsePreference control state。本地 Request/Response `Enabled = false` 不影响 provider advertisement，也不影响已协商 compressed inbound payload 的解压。

压缩只覆盖业务 payload，协议路由前缀保持可解析。发送端先序列化业务 payload，再按当前方向 policy 判断 `Enabled`、最小 payload、绝对节省和比例节省阈值；所有条件都满足才发送压缩结果。解压输出仍受协商后的最大 frame payload 限制。

运行证据：`demo/Compression` 使用应用自定义 provider、相同 wire profile 的不同 encode-only tuning 完成双向压缩并统计 provider 调用；Core 本身不携带具体算法。