# 快速开始

SharpLink 是面向 .NET 10 和 .NET 11 的 RPC 框架。源生成器在编译期为契约生成代理、服务端 Stub 和受支持的 DTO 编解码器。

## 引用

创建一个启用了隐式 using 的 .NET 10 或 .NET 11 控制台项目。下面的例子将契约、服务端和客户端放在同一项目中。在项目文件的 `Project` 元素内添加以下引用。

```xml
<ItemGroup>
  <PackageReference Include="SharpLink.Sdk" Version="4.1.0" />
  <PackageReference Include="SharpLink.Client" Version="4.1.0" />
  <PackageReference Include="SharpLink.Server" Version="4.1.0" />
</ItemGroup>
```

将下方两段代码分别保存到 `Calculator.cs` 和 `Program.cs`，替换项目模板生成的启动代码。执行 `dotnet run`，程序会通过本机 TCP 连接调用加法服务并输出 `42`。请确保端口 19090 空闲。

## 在 Calculator.cs 中定义契约与服务

```csharp
using SharpLink.Sdk;

[RpcContract]
public interface ICalculator : IService
{
    ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken);
}

[RpcService]
public sealed class Calculator : ICalculator
{
    public ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(left + right);
    }
}
```

契约必须是继承 `IService` 的接口。方法返回 `ValueTask`、`ValueTask<T>` 或受支持的 `IAsyncEnumerable<T>` 组合。若方法明确不接受 `CancellationToken`，标注 `[NonCancellable]`，表示业务工作可能在调用方放弃后继续；框架的流泵和资源清理仍可取消。

## 在 Program.cs 中启动 Server 和 Client

```csharp
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Server;

await using var server = SharpLinkServerBuilder.Create()
    .UseTcp(19090, System.Net.IPAddress.Loopback)
    .Build();

await server.StartAsync();

await using var client = SharpLinkClientBuilder.Create()
    .UseTcp("127.0.0.1", 19090)
    .UseRequestTimeout()
    .Build();

using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await client.ConnectAsync(startup.Token);
var calculator = client.GetProxy<ICalculator>();
var value = await calculator.AddAsync(20, 22, CancellationToken.None);
Console.WriteLine(value); // 42

await client.StopAsync();

await server.StopAsync(TimeSpan.FromSeconds(30));
await server.WaitForShutdownAsync();
```

`GetProxy<T>()` 创建本地代理。已有握手绑定时可以直接调用，尚未绑定时首次调用会在请求预算内完成准备。要在开放流量前检查契约，可用 `CreateProxy<T>()` 获取句柄并调用 `PrepareAsync`。连接就绪与契约就绪的区别见[服务发现与韧性](resilience.md)。实际双进程示例见 [Quick Start 客户端](../samples/QuickStart.Client/Program.cs)。

构建客户端前必须显式选择请求超时策略。`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 则明确关闭 Client-wide fallback。没有选择策略时 Build 会失败；方法 `[Timeout]` 和显式传入的父期限仍按各自规则生效。

Client 和 Server 都是异步可释放对象。Server 使用 `StartAsync / WaitForShutdownAsync / StopAsync` 作为唯一 public lifecycle：`StartAsync` 成功后 Server 自己持有 accept/background runtime，`WaitForShutdownAsync` 只观察真正终止，应用信号通过 `StopAsync` 显式触发排空。不要用进程退出替代资源收口。

`SharpLinkClientBuilder` 与 `SharpLinkServerBuilder` 也是一次性构建器：一次 `Build()` 尝试后（成功或
失败）不能继续配置或再次 Build，需要新的运行实例时请创建新的 Builder。Client 在第一次选择
`UseTransport`、`UseEndpoints` 或 `UseEndpointResolver` 时就确定 topology，不能混用或重复替换。
单个静态端点也使用集合写法 `UseEndpoints([endpoint], factory)`。

## 分离部署

按 [QuickStart](../README.md) 拆成三个项目时，客户端和服务端共同引用契约项目。三个项目都显式引用同一版本的 `SharpLink.Sdk`，以便生成契约代码、服务注册代码和对引用程序集的启动注册。

| 项目 | SharpLink 包 |
| --- | --- |
| [契约](../samples/QuickStart.Contracts/QuickStart.Contracts.csproj) | `SharpLink.Sdk` |
| [服务端](../samples/QuickStart.Server/QuickStart.Server.csproj) | `SharpLink.Sdk`、`SharpLink.Server` |
| [客户端](../samples/QuickStart.Client/QuickStart.Client.csproj) | `SharpLink.Sdk`、`SharpLink.Client` |

SDK 携带源生成器，并传递引用 `SharpLink.Abstractions`。生成的契约程序集无需引用 Runtime。客户端与服务端应用包会引入 Runtime，直接使用 Runtime API 的项目应显式引用 `SharpLink.Runtime`。

## 下一步

- [从 4.0 或 3.x 升级到 4.1](migration.md)需要重建契约。3.x 端点还需分组部署。
- 需要服务端回调时，请看 [Peer RPC](peer-rpc.md)。
- 缺少预编译契约时，可用 [CLI](cli.md) 或 [Schema 动态客户端](schema-dynamic-client.md)。Python 与 Node.js 示例见 [JSON-RPC 网关](json-rpc.md)。
- 复杂 DTO、集合和第三方序列化：[契约与序列化](contracts-and-codecs.md)
- 流式、取消、超时和 metadata：[调用、流式与取消](calls-and-streaming.md)
- Host/DI 部署：[Hosting 与服务生命周期](hosting-and-services.md)
