# 跨语言契约中的 UTC 时间戳和 UUID

从 SharpLink 4.1 起，在参数、返回值或流元素上直接使用 `SharpLink.Abstractions` 下的 `PortableTimestamp` 和 `PortableUuid`，即可选择[可移植线格式](portable-wire-profile.md)。无需额外注册编解码器。以下契约用设备 UUID 查询最后一次采样时间。

```csharp
using System;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Sdk;

[RpcContract, SharpLinkDiscoverable]
public interface ISamples : IService
{
    [NonCancellable]
    ValueTask<PortableTimestamp> LastSampleAsync(PortableUuid device);
}

public sealed class Samples : ISamples
{
    public ValueTask<PortableTimestamp> LastSampleAsync(PortableUuid device)
    {
        DateTime utc = ReadUtc(device.Value);
        return ValueTask.FromResult(new PortableTimestamp(utc));
    }

    // 实际应用在这里查询存储。
    private static DateTime ReadUtc(Guid device) => DateTime.UnixEpoch;
}
```

对已注册上述服务的连接，原生客户端可以这样读取结果。

```csharp
var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
var result = await client.GetProxy<ISamples>().LastSampleAsync(new PortableUuid(id));
DateTime utc = result.Value;
```

`[SharpLinkDiscoverable]` 生成 Schema。要让动态客户端查询，还需要在服务端配置[授权和发布范围](cli.md)。按位置传参时，JSON 请求参数为 `["00112233-4455-6677-8899-aabbccddeeff"]`，返回值为 `"1970-01-01T00:00:00Z"`。输入时间戳必须带 `Z`。有偏移量的时间可先取 `DateTimeOffset.UtcDateTime`。构造函数拒绝 `Local` 和 `Unspecified`，避免隐式采用机器时区。

## 核对字节

| 契约类型 | Schema kind | 示例标量载荷 |
|---|---|---|
| `PortableTimestamp` | `Timestamp (20)` | Unix 纪元为 `00 80 b5 f7 f5 7f 9f 08` |
| `PortableUuid` | `Uuid (21)` | 示例设备为 `00 11 22 33 44 55 66 77 88 99 aa bb cc dd ee ff` |

时间戳是从公历 0001-01-01 00:00:00 UTC 起每 100 纳秒计一次的有符号小端 64 位整数。有效范围为 0 到 3155378975999999999，默认值为起点。UUID 按 RFC 4122 网络序排列，允许全零值。两者都可通过 `.Value` 取回 CLR 值。

`LastSampleAsync` 的请求参数在上述 16 字节之前还有长度 `10 00 00 00`。返回业务载荷只有 8 字节。其他语言实现须逐字段读取 `isLengthDelimited`，同时检查整张引用图上的 `isPortable`。

## 兼容性

- 原有 `DateTime` 和 `Guid` 继续使用 `DotNetDateTime (28)` 和 `DotNetGuid (29)`。替换已发布的参数或返回值类型会改变契约指纹。需要渐进升级时，保留旧方法，新增独立命名的方法供客户端切换。
- 原生带标签 DTO 内的新标量分别使用 `Fixed8` 和 `Fixed16`。可空标量单独传输采用 `BuiltInNullable (30)`，数组采用 `GeneratedArray (25)`。这些外层编码需要对应扩展支持。仅支持 Portable Profile 的端点可直接使用示例中的标量签名。
- 整体复制结构体内存的 `UnsafeBlit` 和 SharpPack 的非托管内存布局可能绕开字段编解码器。不要借这类外层对象传递可移植标量。生成器会拒绝为无法验证字段布局的契约生成发现文档。
