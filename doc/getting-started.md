# 快速开始

SharpLink 是面向 .NET 10 和 .NET 11 的 RPC 框架。源生成器在编译期为契约生成代理、服务端 Stub 和受支持的 DTO 编解码器。

## 引用

创建一个启用了隐式 using 的 .NET 10 或 .NET 11 控制台项目。下面的例子将契约、服务端和客户端放在同一项目中。在项目文件的 `Project` 元素内添加以下引用。

```xml
<ItemGroup>
  <PackageReference Include="SharpLink.Core" Version="5.0.0" />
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
using System.Net;
using SharpLink;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var token = timeout.Token;
await using var server = SharpLinkNode.CreateBuilder()
    .ListenTcp("calculator", IPAddress.Loopback, 19090)
    .AllowAnonymous("calculator").Build();
await using var service = await server.CreateServiceAsync<ICalculator>(
    new Calculator(), Expose.On("calculator"), token);
await server.StartAsync(token);

await using var client = SharpLinkNode.CreateBuilder()
    .DialTcp("server", "127.0.0.1", 19090)
    .AllowAnonymous("server").Build();
await client.StartAsync(token);
await using var session = await client.OpenSessionAsync("server", token);
var calculator = session.GetProxy<ICalculator>();
Console.WriteLine(await calculator.AddAsync(20, 22, token)); // 42
```

`CreateServiceAsync` 返回服务注册句柄。作用域结束时，`await using` 依次释放会话、拨号节点、服务注册和监听节点。这个本机示例显式允许匿名。向外部开放时请配置 TLS、身份验证和可见范围。需要多个会话时可多次调用 `OpenSessionAsync`，也可以在同一个节点上配置监听和拨号端点。

## 分离部署

按 [QuickStart](../README.md) 拆成三个项目时，客户端和服务端共同引用契约项目。应用包会传递引入同版 SDK。

| 项目 | SharpLink 包 |
| --- | --- |
| [契约](../samples/QuickStart.Contracts/QuickStart.Contracts.csproj) | `SharpLink.Sdk` |
| [服务端](../samples/QuickStart.Server/QuickStart.Server.csproj) | `SharpLink.Core` |
| [客户端](../samples/QuickStart.Client/QuickStart.Client.csproj) | `SharpLink.Core` |

SDK 携带源生成器，并传递引用 `SharpLink.Abstractions`。生成的契约程序集无需引用 Runtime。客户端与服务端应用包会引入 Runtime，直接使用 Runtime API 的项目应显式引用 `SharpLink.Runtime`。

## 下一步

- [升级到 5.0](migration.md) 需要重新生成契约并分组部署。
- 需要服务端回调时，请看 [Peer RPC](peer-rpc.md)。
- 缺少预编译契约时，可用 [CLI](cli.md) 或 [Schema 动态客户端](schema-dynamic-client.md)。Python 与 Node.js 示例见 [JSON-RPC 网关](json-rpc.md)。
- 复杂 DTO、集合和第三方序列化：[契约与序列化](contracts-and-codecs.md)
- 流式、取消、超时和 metadata：[调用、流式与取消](calls-and-streaming.md)
- Host/DI 部署：[Hosting 与服务生命周期](hosting-and-services.md)
