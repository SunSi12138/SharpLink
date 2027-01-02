# SharpLink

![SharpLink 图标](https://raw.githubusercontent.com/SunSi12138/SharpLink/main/assets/sharplink-icon.png)

[![PR Quick](https://github.com/SunSi12138/SharpLink/actions/workflows/pr-quick.yml/badge.svg)](https://github.com/SunSi12138/SharpLink/actions/workflows/pr-quick.yml)
[![Nightly Regression](https://github.com/SunSi12138/SharpLink/actions/workflows/nightly.yml/badge.svg)](https://github.com/SunSi12138/SharpLink/actions/workflows/nightly.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

SharpLink 是面向 .NET 10 和 .NET 11 的 RPC 框架。源生成器在编译时为契约生成代理、服务端 Stub 和 DTO 编解码器。5.0 的 `SharpLinkNode` 可以同时监听和拨号。连接建立后，双方都可以在同一会话上调用对方显式发布的服务。

**5.0 正在开发，尚未发布。** 从[单项目示例](doc/getting-started.md)或下方三个项目开始。升级时请按[迁移指南](doc/migration.md)用 Generated API 7 重新生成契约，重建应用与插件。5.0 使用 [Protocol v4](doc/protocol-v4.md)，与 4.x 分组部署。

## 安装与 package map

仓库内的 Quick Start 默认引用源码。独立项目先配置包含同一批候选包的本地 NuGet 源，再将下文的 `5.0.0` 替换为实际构建版本。完整依赖见[包与消费者边界](doc/nuget-package-boundaries.md)。

| 项目 | 包或命令 | 用途 |
| --- | --- | --- |
| 契约 | `SharpLink.Sdk` | 定义接口和 DTO，生成代理、Stub 和编解码器 |
| 应用 | `SharpLink.Core` | 在同一个 Node 上监听、拨号、发布服务和调用对端 |
| QUIC（可选） | `SharpLink.Transport.Quic` | 在一个 QUIC 连接上建立多个独立会话 |
| Host/DI（可选） | `SharpLink.Hosting` | `Microsoft.Extensions.Hosting` / DI 集成 |
| 契约发现与动态调用 | `SharpLink.Schema`、`SharpLink.DynamicClient` | [无需预编译契约即可检查 Schema、绑定和调用](doc/schema-dynamic-client.md) |
| JIT 动态类型（可选） | `SharpLink.DynamicClient.Emit` | [为已发现的契约生成可回收的本地 DTO 和编解码器](doc/dynamic-client-emit.md) |
| JSON-RPC | `SharpLink.Interop.JsonRpc` | [ASP.NET Core 网关与 Python、Node.js 客户端](doc/json-rpc.md) |
| 命令行 | `dotnet tool install --global SharpLink.Cli --version 5.0.0` | [列出契约、调用方法或拉取 C# 接口](doc/cli.md) |

`SharpLink.Core` 传递引用 `SharpLink.Sdk`。SDK 自带 `SharpLink.Generator.dll`，并引入 `SharpLink.Abstractions`。纯契约项目无需安装 `SharpLink.Runtime` 或单独安装生成器。

## Quick Start：Contracts → Server → Client

**在仓库中运行**需要符合 [global.json](global.json) 的 .NET 11 SDK（11.0.100，`latestPatch`）和 .NET 10 运行时。先在仓库根目录启动服务端，看到 `QUICKSTART_SERVER_READY` 后，在另一终端从仓库根目录启动客户端。

```bash
dotnet run --project samples/QuickStart.Server
dotnet run --project samples/QuickStart.Client
```

**在仓库外创建项目**可用 .NET 10 或 .NET 11 SDK。以下示例面向 `net10.0`，运行时需要 .NET 10。在 .NET 11 SDK 下也可将三个项目一起改为 `net11.0`。先配置好本地候选包源。

在空目录执行以下命令。

```bash
mkdir SharpLinkQuickStart
cd SharpLinkQuickStart

dotnet new classlib -n QuickStart.Contracts -f net10.0
dotnet new console -n QuickStart.Server -f net10.0
dotnet new console -n QuickStart.Client -f net10.0

dotnet add QuickStart.Contracts package SharpLink.Sdk --version 5.0.0

dotnet add QuickStart.Server reference QuickStart.Contracts/QuickStart.Contracts.csproj
dotnet add QuickStart.Server package SharpLink.Core --version 5.0.0

dotnet add QuickStart.Client reference QuickStart.Contracts/QuickStart.Contracts.csproj
dotnet add QuickStart.Client package SharpLink.Core --version 5.0.0
```

### 1. Contracts

完整源码见 [`samples/QuickStart.Contracts/GreetingContracts.cs`](samples/QuickStart.Contracts/GreetingContracts.cs)

将完整文件复制到 `QuickStart.Contracts` 项目。以下节选展示业务接口，文件中还定义了请求和响应 DTO。

```csharp
[RpcContract]
public interface IGreetingService : IService
{
    ValueTask<GreetingReply> GreetAsync(
        GreetingRequest request,
        CancellationToken cancellationToken);
}
```

### 2. Server

完整源码见 [`samples/QuickStart.Server/Program.cs`](samples/QuickStart.Server/Program.cs)

用上面的完整文件替换 `QuickStart.Server/Program.cs`。以下节选将 `IGreetingService` 实例发布到仅监听本机的匿名端点。

```csharp
await using var server = SharpLinkNode.CreateBuilder()
    .ListenTcp("greeting", IPAddress.Loopback, 50051)
    .AllowAnonymous("greeting")
    .Build();
await using var service = await server.CreateServiceAsync<IGreetingService>(
    new GreetingService(), Expose.On("greeting"));
await server.StartAsync();
```

服务注册句柄应覆盖整个服务期。示例收到 Ctrl+C 后调用 `StopAsync(TimeSpan.FromSeconds(5))`，停止新请求并排空已进入的调用。

### 3. Client

完整源码见 [`samples/QuickStart.Client/Program.cs`](samples/QuickStart.Client/Program.cs)

用上面的完整文件替换 `QuickStart.Client/Program.cs`。打开会话后调用 `GetProxy<T>()`，首次调用时会准备缺少的契约绑定。

```csharp
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await using var client = SharpLinkNode.CreateBuilder()
    .DialTcp("greeting", "127.0.0.1", 50051)
    .AllowAnonymous("greeting")
    .Build();
await client.StartAsync(timeout.Token);
await using var session = await client.OpenSessionAsync("greeting", timeout.Token);
var greetings = session.GetProxy<IGreetingService>();
var reply = await greetings.GreetAsync(
    new GreetingRequest { Name = "SharpLink" },
    timeout.Token);
Console.WriteLine($"QUICKSTART_CLIENT_PASS response={reply.Message}");
```

在 `SharpLinkQuickStart` 目录下依次从两个终端启动服务端和客户端。

```bash
dotnet run --project QuickStart.Server
dotnet run --project QuickStart.Client
```

两种运行方式的客户端预期输出相同。

```text
QUICKSTART_CLIENT_PASS response=Hello, SharpLink!
```

客户端的 `await using` 先释放会话，再释放节点。服务端可用 Ctrl+C 停止。

[包验证脚本](eng/run-quickstart-package-smoke.sh)会把三个 [Quick Start 项目](samples/) 复制到临时目录，在独立的 NuGet 缓存中还原本地候选包，构建项目并检查上述输出。

### Semantic Quick Reference

下表适用于 5.0 Node 原生 RPC。节点和会话的默认值见 [NodeLimits](src/SharpLink.Server/Node/SharpLinkNodeBuilder.cs)。

| 问题 | 简短答案 | 进一步阅读 |
| --- | --- | --- |
| 节点启动后可以立即调用吗？ | `StartAsync` 完成本地启动。对命名拨号端点调用 `OpenSessionAsync` 取得会话。使用 `CreateTargetAsync` 管理连接池时，可用 `target.WaitForReadyAsync(timeout, ct)` 等待端点数和会话数达标。 | [启动与服务生命周期](doc/hosting-and-services.md)、[目标与就绪条件](src/SharpLink.Server/Node/NodeTargets.cs) |
| 需要先绑定契约吗？ | `session.GetProxy<T>()` 默认在首次调用时按需绑定。预热时用 `session.CreateProxy<T>()` 取得句柄，等待 `proxy.PrepareAsync(timeout, ct)`，再调用 `proxy.Service` 上的方法。 | [公开 RPC 语义](doc/public-rpc-semantics.md) |
| 换连接后能复用代理吗？ | 会话代理固定在原会话。需要跟随连接池变化时，用 `target.GetProxy<T>()`。同一 `RpcTarget` 上的 `ReplaceAsync` 成功后，新调用使用新的会话集合，在途流留在原会话。 | [代理与选路](doc/public-rpc-semantics.md) |
| 哪些步骤共享超时预算？ | `NodeLimits.CallTimeout` 默认 30 秒，覆盖按需绑定、排队、发送、响应或流、重试与退避。发送前刷新剩余时间。事先建连和显式准备各有自己的等待期限。 | [调用与流](doc/calls-and-streaming.md)、[Protocol v4](doc/protocol-v4.md) |
| OneWay 成功意味着什么？ | 发送方等待本地传输完成请求帧的 `Flush`，有输入流时还要等上传结束。成功不代表远端已执行。需要确认远端业务结果时，请使用有响应的 RPC。 | [调用与流](doc/calls-and-streaming.md) |
| 断连或超时后能重试吗？ | 超时或断连时，远端可能已执行。`NodeLimits.MaxIdempotentAttempts` 默认为 1。调高后，只会在剩余预算内重试标记了 `[Idempotent]` 的 Unary。部分 `Unavailable` 或 `ResourceExhausted` 失败符合条件。 | [重试与结果未知](doc/public-rpc-semantics.md) |

## 语义与功能文档

- [5.0 文档首页](doc/index.md)列出入门、迁移、工程资料和历史文档。
- [同一会话的双向调用测试](test/SharpLink.IntegrationTests/NodeV5Tests.cs)展示共享运行时、回调、多输入流和双工调用。
- [传输与部署](doc/transports.md)开头的「5.0 节点和 QUIC」介绍会话复用。可运行示例见 [QUIC](samples/Quic/README.md) 和 [JSON-RPC 网关](samples/JsonRpc.Gateway/README.md)。
- [RFC-501 至 RFC-530](doc/rfc/5.0/README.md)记录设计提案。按提交查看[验收进度](doc/rfc/5.0/PROGRESS.md)和[测试证据](doc/rfc/5.0/TEST-EVIDENCE.md)。

## 旧版 Builder 与历史资料

### Production-shaped template

[契约](samples/ProductionTemplate.Contracts/)、[服务端](samples/ProductionTemplate.Server/) 和 [客户端](samples/ProductionTemplate.Client/) 模板使用 `SharpLinkServerBuilder` 和 `SharpLinkClientBuilder`。模板的限额、超时与遥测设置仅供维护旧版 Builder 时参考。

服务端从 `SHARPLINK_TLS_CERT_PATH` 读取部署方提供的 PKCS#12 证书，密码由 `SHARPLINK_TLS_CERT_PASSWORD` 提供。客户端默认连接 `127.0.0.1:50052`，使用 `localhost` 验证证书。按部署环境设置 `SHARPLINK_SERVER_IP` 和 `SHARPLINK_TLS_TARGET_HOST`。在仓库根目录分别从两个终端运行以下命令。

```bash
dotnet run --project samples/ProductionTemplate.Server
dotnet run --project samples/ProductionTemplate.Client
```

### 旧版文档

- [契约与 Codec](doc/contracts-and-codecs.md)、[共享运行时](doc/shared-runtime-context.md)、[Peer RPC](doc/peer-rpc.md)、[Protocol v3](doc/protocol-v3.md) 及其[可移植线格式](doc/portable-wire-profile.md)
- [安全](doc/security.md)、[接入控制](doc/admission-control.md)、[服务发现与韧性](doc/resilience.md)、[多集群和动态模块](doc/dynamic-modules-and-multicluster.md)
- [强类型拦截器](doc/observability.md#全局强类型拦截器)、[可观测性](doc/observability.md)、[限制与调优](doc/limits-and-tuning.md)、[容量与驻留](doc/resource-capacity-and-retention.md)、[故障排查](doc/troubleshooting.md)
- [架构](doc/architecture.md)、[3.3.0 示例](https://github.com/SunSi12138/SharpLink/blob/v3.3.0/README.md)、[2.0.3 示例](https://github.com/SunSi12138/SharpLink/blob/v2.0.3/README.md)

## Developer / repository build

从仓库根目录构建并运行测试。[CI 工具链](.github/actions/setup-dotnet/action.yml)同时安装 .NET 11 和 .NET 10。

```bash
dotnet build Sharplink.slnx -c Release
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj -c Release
dotnet test --project test/SharpLink.Generator.Tests/SharpLink.Generator.Tests.csproj -c Release
dotnet run --project test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj -c Release -- --timeout 120s
```

[demo](demo/) 中的示例覆盖单项功能，多数沿用旧版 Builder。新应用请从 `samples/QuickStart.*` 开始。

## Contributing / release

- [贡献指南](CONTRIBUTING.md)与[发布流程](doc/releasing.md)
- 请按 [SECURITY.md](SECURITY.md) 私下报告安全漏洞，避免创建公开 Issue。
- [更新日志](CHANGELOG.md)

SharpLink 使用 MIT License。
