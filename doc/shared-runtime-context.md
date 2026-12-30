# 在同一进程共享运行时上下文

从 4.1 起，节点可以一边接受连接，一边主动连向其他节点。把同一个 `SharpLinkRuntimeContext` 交给多个端点，可以复用生成的编解码器、适配器作用域及缓冲池。省略共享配置时，每个构建器仍创建并管理自己的运行时。

## 应用持有上下文

下面的示例沿用[快速入门契约](../samples/QuickStart.Contracts/GreetingContracts.cs)和[服务实现](../samples/QuickStart.Server/Program.cs)。在同一项目中引用契约、`SharpLink.Sdk`、`SharpLink.Client` 和 `SharpLink.Server`，并将带有 `[RpcService]` 的实现编译到此项目。示例让客户端回连本地监听端，便于直接验证调用。实际组网时可将外连地址改为另一节点的地址。

```csharp
using System.Net;
using QuickStart.Contracts;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;
using SharpLink.Sdk;

[assembly: SharpLinkRpcContracts(typeof(IGreetingService))]

using var runtime = new SharpLinkRuntimeContextBuilder()
    .Configure(options => options.Protocol.MaxMetadataBytes = 4096)
    .ConfigureBufferPool(pool => pool.InitialCapacity = 2048)
    .UseTimeProvider(TimeProvider.System)
    .Build();

await using var server = SharpLinkServerBuilder.Create()
    .UseRuntimeContext(runtime)
    .EnableService<IGreetingService>()
    .UseTcp(50051, IPAddress.Loopback)
    .Build();

await using var client = SharpLinkClientBuilder.Create()
    .UseRuntimeContext(runtime)
    .UseRequestTimeout(TimeSpan.FromSeconds(5))
    .UseTcp("127.0.0.1", 50051)
    .Build();

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await server.StartAsync(timeout.Token);
await client.ConnectAsync(timeout.Token);
var reply = await client.GetProxy<IGreetingService>().GreetAsync(
    new GreetingRequest { Name = "SharpLink" }, timeout.Token);
Console.WriteLine(reply.Message);
await client.StopAsync();
await server.StopAsync(TimeSpan.FromSeconds(5));
```

**共享模式下监听端只开放显式选择的服务。** 用 `EnableService<T>()` 启用生成的实现，或用 `ReplaceService<T>()` 提供实例或工厂。外连端要接受反向调用，仍需在该客户端上调用 `AddService<T>()`，并由对端启用 [Peer RPC](peer-rpc.md)。只有编解码器或契约清单不授予调用权限。各端点独立处理认证、准入、拦截器、版本审批和通知。

## 由 Generic Host 管理

引用 `SharpLink.Hosting`，在宿主注册阶段调用一次 `AddSharpLink()`。沿用上面的服务和命名空间，并导入 `SharpLink.Hosting`。此处 `services` 为宿主的 `IServiceCollection`。

```csharp
services.AddSharpLink(runtime => runtime
    .ConfigureBufferPool(pool => pool.InitialCapacity = 2048));
services.AddSharpLinkServer(server => server
    .EnableService<IGreetingService>()
    .UseTcp(50051, IPAddress.Loopback));
services.AddSharpLinkClient(client => client
    .UseRequestTimeout()
    .UseTcp("127.0.0.1", 50051));
```

三个注册入口可以按任意顺序配置。宿主按需创建一个 `SharpLinkRuntimeContext` 单例，由两个托管服务在启动时绑定。用 `ISharpLinkClientAccessor.GetClientAsync()` 取得已启动的客户端，依赖远端就绪的工作还应等待 `WaitForReadyAsync()`。用宿主的异步释放路径清理资源。多集群协调器的子客户端不会自动加入此上下文。

若应用已经持有独立上下文，可在两个托管端点的回调中分别调用 `UseRuntimeContext(runtime)`，此时省略 `AddSharpLink()`，由应用在宿主退出后释放上下文。

### 启动前释放资源

`UseTcp` 在配置时就绑定端口。首次调用 `AddSharpLinkServer` 或 `AddSharpLinkClient` 时，若新构建器的配置回调抛出异常，SharpLink 会立即释放该构建器已接管的监听器或传输工厂。重复注册时若回调失败，原构建器仍由原注册持有，回调已做的修改会保留。

**只调用宿主的 `Build()` 不保证容器已接管传输资源。** 如果应用可能在 `StartAsync` 前退出，可在构建后立即解析共享上下文。下面的示例引用 `Microsoft.Extensions.Hosting` 和 `SharpLink.Hosting`，使用默认 Generic Host，在离开作用域时释放监听端口，无需启动服务。

```csharp
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;
using SharpLink.Runtime;
using SharpLink.Server;

var builder = Host.CreateApplicationBuilder();
builder.Services.AddSharpLink();
builder.Services.AddSharpLinkServer(server => server.UseTcp(0));

var host = builder.Build();
await using var owner = (IAsyncDisposable)host;
_ = host.Services.GetRequiredService<SharpLinkRuntimeContext>();
```

解析共享上下文失败时，SharpLink 会回滚两个构建器尚未移交的传输资源。若使用应用持有的上下文，可改为解析 `host.Services.GetServices<IHostedService>()`，这也会创建其他托管服务。托管服务已解析后，即使后续启动失败、宿主跳过 `StopAsync`，异步释放宿主也会清理已接管的端点。直接使用 `ServiceProvider` 时也需先解析共享上下文或托管服务。若从未触发解析，放弃配置时应由调用方释放自行创建的监听器和传输工厂。

## 配置和释放边界

| 范围 | 行为 |
| --- | --- |
| 共享配置 | 在 `SharpLinkRuntimeContextBuilder` 一次设置协议、流控、压缩能力、性能配置、缓冲池、状态存储和时钟。重复选择上下文或混用端点的 `UseRuntime`、`UseProtocol`、`UseTimeProvider`、`UseBufferWriterPool`、`UseStateStoreConcurrency` 会抛出 `InvalidOperationException`。 |
| 端点和会话 | 连接、心跳、请求超时、发送策略、待完成调用、路由和流控计数各自独立。各端点使用相同的 `TimeProvider` 创建自己的计时器。应用持有并负责释放自定义时钟。 |
| 遥测 | 继续订阅进程级 `SharpLink` Meter、`SharpLink.Client` 和 `SharpLink.Server` ActivitySource。调用角色决定 `rpc.side`，共享上下文不会合并身份或连接。 |
| 静态清单 | 先加载静态契约和服务程序集。上下文构建时捕获一次清单，此后加入的端点复用同一快照。 |
| 动态程序集 | 只向需要使用该代次的端点获取[可选注册接口](dynamic-modules-and-multicluster.md#动态程序集注册)，再调用 `RegisterAssembly`。每个端点需显式注册其依赖。相同 `Assembly` 实例共享编解码器和适配器，来自不同加载上下文的代次按实例区分。先卸载依赖方，再卸载其依赖。单端 `ReferencesReleased` 只表示本端退出，所有使用该代次的端点都已退出后才可回收其共享资源。 |

每个成功构建的端点占用一个引用，构建失败会回滚本次申请。端点停止并完成清理后归还引用。所有者调用 `Dispose()` 后，新的端点绑定或构建会抛出 `ObjectDisposedException`。现有端点仍可工作，最后一个端点完成清理后释放池、编解码器和适配器。推荐按示例先声明上下文、再声明端点，让作用域结束时按相反顺序释放。

延伸阅读见[动态模块与多集群](dynamic-modules-and-multicluster.md)和[托管与服务生命周期](hosting-and-services.md)。
