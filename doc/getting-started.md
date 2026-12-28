# 快速开始

SharpLink 是面向 .NET 10 和 .NET 11 的 RPC 框架。源生成器在编译期为契约生成代理、服务端 Stub 和受支持的 DTO 编解码器。

## 引用

契约项目通常只需引用 `SharpLink.Sdk`；Client、Server 或 Hosting 应用再引用对应应用包。SDK 依赖 Abstractions，使用 Runtime 的项目需要显式引用它。独立项目可从 NuGet.org 安装同一版本的包。测试候选版本时请使用同一构建的本地包，并把下方版本号换成实际包版本。

```xml
<ItemGroup>
  <PackageReference Include="SharpLink.Sdk" Version="4.0.0" />
  <PackageReference Include="SharpLink.Client" Version="4.0.0" />
  <PackageReference Include="SharpLink.Server" Version="4.0.0" />
</ItemGroup>
```

SDK 包依赖 Abstractions 并携带 Source Generator；不要另外把 Generator 当运行时依赖发布。纯契约项目不需要引用 Runtime；直接使用 Runtime API 的项目则应显式引用 `SharpLink.Runtime`，不能依赖 SDK 带入。

## 定义契约与服务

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

## 启动 Server 和 Client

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

每个 Client 都必须在 Build 前显式选择请求超时策略：`UseRequestTimeout()` 使用推荐的 30 秒 Unary fallback，`UseRequestTimeout(timeout)` 使用自定义 fallback，`DisableRequestTimeout()` 则明确关闭 Client-wide fallback。没有选择策略时 Build 会失败；方法 `[Timeout]` 和显式传入的父期限 仍按各自规则生效。

Client 和 Server 都是异步可释放对象。Server 使用 `StartAsync / WaitForShutdownAsync / StopAsync` 作为唯一 public lifecycle：`StartAsync` 成功后 Server 自己持有 accept/background runtime，`WaitForShutdownAsync` 只观察真正终止，应用信号通过 `StopAsync` 显式触发排空。不要用进程退出替代资源收口。

`SharpLinkClientBuilder` 与 `SharpLinkServerBuilder` 也是一次性构建器：一次 `Build()` 尝试后（成功或
失败）不能继续配置或再次 Build，需要新的运行实例时请创建新的 Builder。Client 在第一次选择
`UseTransport`、`UseEndpoint(s)` 或 `UseEndpointResolver` 时就确定 topology，不能混用或重复替换。
这保证 transport/resolver 所有权和静态 endpoint 快照只有一个明确归属。

## 分离部署

推荐把契约放在独立程序集，由 Client 和 Server 共同引用。契约程序集只需引用 `SharpLink.Sdk`；SDK 会传递引入生成 Proxy、Stub、Codec 与 Manifest 所需的 Abstractions，并自动携带 Source Generator。生成的契约程序集不引用 Runtime。Client 和 Server 项目再分别引用契约程序集及自身所需的 `SharpLink.Client` 或 `SharpLink.Server` 包，这些应用包负责引入 Runtime。完整结构见：

- `demo/SeparatedContracts`
- `demo/SeparatedServer`
- `demo/SeparatedClient`

## 下一步

- [从 3.x 升级到 4.0](migration.md)需要重建契约并分组部署。
- 需要服务端回调时，请看 [Peer RPC](peer-rpc.md)。
- 缺少预编译契约时，可用 [CLI](cli.md) 或 [Schema 动态客户端](schema-dynamic-client.md)。Python 与 Node.js 示例见 [JSON-RPC 网关](json-rpc.md)。

- 复杂 DTO、集合和第三方序列化：[契约与序列化](contracts-and-codecs.md)
- 流式、取消、超时和 metadata：[调用、流式与取消](calls-and-streaming.md)
- Host/DI 部署：[Hosting 与服务生命周期](hosting-and-services.md)
