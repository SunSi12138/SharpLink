# Hosting 与服务生命周期

本文先介绍 5.0 候选版的命名节点、[服务生命周期](#node-service-lifetimes)和[排空](#node-service-drain)。5.0 与 4.x 不兼容。维护旧应用可直接查看 [4.x 托管说明](#legacy-hosting)，升级步骤见[迁移指南](migration.md)。

## 5.0 命名节点与健康检查

应用引用 `SharpLink.Hosting`，契约和实现可以直接使用[快速开始的计算器](getting-started.md)。下面的本机示例将服务发布到名为 `api` 的监听入口。在 `Host.CreateApplicationBuilder()` 与 `Build()` 之间配置注册。

```csharp
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink;
using SharpLink.Hosting;

var builder = Host.CreateApplicationBuilder();
builder.Services
    .AddSharpLinkNode("worker", node => node
        .ListenTcp("api", IPAddress.Loopback, 19090)
        .AllowAnonymous("api"))
    .AddSharpLinkService<ICalculator, Calculator>("worker", Expose.On("api"))
    .AddSharpLinkReadinessCheck("worker", "calculator-ready",
        local: [("api", typeof(ICalculator))]);
using var host = builder.Build();
await host.RunAsync();
```

启动后通过 `ISharpLinkNodeAccessor.GetNode("worker")` 取得同一节点。每个命名节点自动获得 `live` 检查。上例另注册标记为 `ready` 的本地检查。它读取当前目录，服务撤回后会报告不可用。合约参数为 `null` 时只检查入口。若指定的是拨号入口，必须仍有能接收反调的活跃会话。

需要远端检查时，在 `AddSharpLinkReadinessCheck` 传入目标名 `target`，或单独调用 `AddSharpLinkTargetHealthCheck`。目标由应用在本地节点启动后创建。检查只采纳方向、绑定、身份和要求的作用域都符合条件的就绪会话，并分别核对端点数与会话数。

### 业务探针

在拨号端调用 `AddSharpLinkProbeHealthCheck<ICalculator>`，传入节点名、检查名、目标名、独立超时和探针委托。例如，以下代码假定已注册名为 `monitor` 的节点，其 `calculator` 目标通过配置了凭据的拨号入口连接服务端。

```csharp
services.AddSharpLinkProbeHealthCheck<ICalculator>(
    "monitor", "calculator-rpc", "calculator", TimeSpan.FromSeconds(2),
    async (proxy, ct) => await proxy.AddAsync(20, 22, ct) == 42);
```

发布者用 `Expose.On("api").AllowHealthProbes("probe")` 允许业务探针，并在已认证的调用方身份中授予 `probe` 作用域。原有的契约和方法权限、准入与容量约束仍然生效。探针不改变灰度健康样本。选用无副作用的业务方法，使用检查提供的代理和取消令牌，在委托返回前完成枚举。超时会结束本次等待，不能强制终止不响应取消的应用代码。

组合检查按顺序返回最先阻塞的阶段。查看 `HealthReportEntry.Data["stage"]`，成功时无需读取此字段。

| 值 | 检查结果 |
|---|---|
| `node` | 节点未运行 |
| `endpoint` | 必需入口未开放，或拨号入口不能接收反调 |
| `service` | 必需契约未在指定入口发布 |
| `target` | 目标缺失、尚未就绪，或探针返回前目标已换代 |
| `probe` | 业务验证失败 |
| `probe_timeout` | 业务探针用尽独立期限 |

[实包消费者](../eng/v5-consumers/Program.cs)展示从目标尚未建立、探针成功到撤回旧池的完整过程。[控制面变更](configuration-lifetimes.md#node-target-changes)说明如何处理拒绝与排空。

<a id="node-service-lifetimes"></a>
## 5.0 服务激活与 DI 所有权

`AddSharpLinkService<TContract, TImplementation>` 在宿主启动时显式发布服务，默认使用 `RpcLifetime.Singleton`。发布和目录检查都不会调用服务工厂。请求通过准入后，节点按需激活服务。业务探针也可能触发首次激活。

| `RpcLifetime` | 何时激活 | 节点何时清理所持资源 |
|---|---|---|
| `Call` | 每次入站执行时 | 本次执行、流枚举和[取消回调](#node-call-completion)结束后 |
| `Session` | 同一会话首次使用该服务代次时 | 会话关闭或该代退役，相关调用都退出后 |
| `Singleton` | 每个服务代次首次使用时 | 该代退役且最后一次使用结束后 |

`Session` 和 `Singleton` 只缓存成功的激活结果。共享实例要能处理并发调用。若激活失败，后续调用可以重新激活。使用 Microsoft DI 时，节点为 `Call` 和 `Session` 的每次激活创建并释放子作用域，`Singleton` 使用根容器。节点只借用根容器。

- 宿主已将实现类型 `TImplementation` 注册到 DI 时，节点只借用解析出的实例，释放责任按原 DI 注册规则确定。即使选择 `Call`，DI 单例仍会复用。未注册时，节点用 `ActivatorUtilities` 创建实例并按上表释放。
- 向 `CreateServiceAsync` 直接传入实例，仍由调用方负责释放。
- 如果工厂通过传入的 `IServiceProvider` 直接解析并返回实例，原容器或作用域保留释放责任。工厂另行创建的实例由节点管理。同一可释放实例只能交给节点代管一次。节点释放自有实例时优先调用 `DisposeAsync()`，随后清理所建作用域。

<a id="node-call-completion"></a>
### 成功回复与取消回调

**原生会话上的一元调用正常完成时，也会触发取消回调。** 节点选定成功回复后，会在释放服务租约前取消传给服务方法的 `CancellationToken`。这次通知不会改变已选定的结果。不要仅凭回调被触发就回滚业务操作。若只需在方法执行期间响应取消，请在退出方法前注销回调。

调用方可能已收到结果，服务端的取消回调却仍在运行。回调应尽快返回，避免等待当前服务排空。处理器退出后，节点按本次调用持有的资源归还业务并发名额。

- 若本次调用独占实例或作用域，节点要等回调退出并完成相应清理后才归还名额。即使响应写入受阻，清理和归还名额也能继续。
- 若只借用会话实例或单例，节点可以先归还名额，仍为回调保留会话和服务代次的引用。因此 `AdmissionSnapshot.Active` 已归零时，旧代仍可能有未结束的调用。

令牌标记为已取消时，令牌源仍可能在使用中。若回调使服务清理延后，本次调用的清理和响应写入可以按任意顺序结束。两项都结束后，节点才释放调用令牌源。

<a id="node-service-drain"></a>
### 替换、撤回与排空

`ReplaceServiceAsync` 或 `RemoveServiceAsync` 成功返回时，变更已在本地生效。用回执上的 `Retirement.WhenReleased` 等待旧代清理。自行持有的旧实例应等所有使用它的注册都排空后再释放。

`Retirement.WaitAsync(ct)` 的令牌只取消本次等待。`Retirement.DrainAsync(grace, ct)` 在宽限期届满仍未排空时请求剩余调用协作取消并返回 `false`，不会强制释放正在使用的资源。节点的 `StopAsync` 也可能在清理完成前返回。`SharpLinkNode.DisposeAsync()` 会等待剩余清理，阻塞的回调可能让它一直等待。

<a id="legacy-hosting"></a>
## 4.x 托管说明

以下各节保留 4.x 的客户端、服务端和自动注册用法。5.0 节点使用上文的显式服务注册和 `RpcLifetime`。

### Generic Host

用 `AddSharpLinkServer` 和 `AddSharpLinkClient` 注册构建器、托管服务与就绪检查。配置阶段已经创建的监听器、传输工厂或解析器由构建器持有。保留返回值直至宿主运行结束，可以在宿主构建失败或从未启动时释放这些资源。

```csharp
using Microsoft.Extensions.Hosting;
using SharpLink.Client;
using SharpLink.Hosting;
using SharpLink.Server;

var app = Host.CreateApplicationBuilder(args);
using var serverBuilder = app.Services.AddSharpLinkServer(builder => builder.UseTcp(19090));
using var clientBuilder = app.Services.AddSharpLinkClient(builder => builder
    .UseTcp("127.0.0.1", 19090)
    .UseRequestTimeout());
await app.Build().RunAsync();
```

`AddSharpLinkMultiClusterClient` 返回的构建器遵守相同约定。依赖注入容器按需创建托管服务。如果宿主没有解析它，销毁宿主本身不会释放预先注册的构建器实例。请把 `using` 放在持有宿主的外层作用域。只负责注册服务的方法应将构建器交回宿主所有者，不要在该方法返回时就释放。

直接使用 `Create()` 时也可用 `using` 管理构建器。在选项回调返回后调用 `Build()` 或 `Dispose()`。构建成功后，释放构建器不会关闭已经交付的端点。独立构建的端点应另行调用 `DisposeAsync()`。多集群预检查失败时可以修正配置后重试，放弃重试时释放构建器会一并清理未构建的子客户端。

重复调用同一种 `AddSharpLinkServer`、`AddSharpLinkClient` 或
`AddSharpLinkMultiClusterClient` 会复用 **DI 中实际注册的 Builder 实例**，
并对该实例执行后续 `configure` 回调；HostedService 和同名 health check
只注册一次。已存在的 Builder 如果通过类型/工厂（而非 Singleton 实例）
注册，或同一 Builder 类型存在多份非 keyed 注册，则调用会明确抛出配置错误。
不会创建新的、随后被 `TryAddSingleton` 忽略的临时 Builder，
也不会把后续 `Use*` 配置悄悄丢弃。
每个角色的 health check 独立保持幂等；提前注册 HostedService 不会阻止
Hosting 扩展补齐对应的 readiness health check。

Hosted Client 与直接构建的 Client 一样，必须显式选择 `UseRequestTimeout()`、`UseRequestTimeout(timeout)` 或 `DisableRequestTimeout()`；未指定会在 Host materialize Client 时失败。

Host 启动 Client/Server，停止时执行有界排空和异步释放。Server HostedService 直接映射 `StartAsync / StopAsync`，不再持有独立的 accept-loop task 或 lifetime CTS；长期 accept/background runtime 由 Server 自己持有和观察。Client HostedService 调用 `StartAsync` 启动本地 runtime 与连接 supervisor；它不会等待远端 endpoint ready，因此远端暂时不可用不会阻塞整个 Generic Host 启动。通过 `ISharpLinkClientAccessor.GetClientAsync` 等待 hosted Client 本地 runtime 发布；不要在容器构建期间同步阻塞获取连接。

运行中的 multi-cluster Client 执行 `AddClusterAsync` 时，Add transaction 只等待新 child 的本地 `StartAsync` 和最终 snapshot revalidation/publication，不等待远端 Ready。新 cluster 可以以 Connecting/Reconnecting/NotReady 状态被发布并由自己的 supervisor 持续收敛；其它 Ready cluster 仍可独立路由。`ReplaceClusterAsync` 保持 availability-first：replacement candidate 必须先连接成功，再原子替换 old cluster。
Server 的 canonical lifecycle 只有 `StartAsync / WaitForShutdownAsync / StopAsync`；public `RunAsync` 已移除。`LifecycleState` 描述 `Created/Starting/Running/Draining/Stopped/Faulted`，而 `HealthStatus` 单独描述本地 serving readiness。`StartAsync` 成功意味着 Server-owned accept infrastructure 已建立且 lifecycle 已发布为 `Running`；完成 startup 后，调用方传入的 startup cancellation token 不再拥有 Server lifetime。

当前内置 socket listener 在 transport 构造时同步完成 bind/listen，因此端口占用、地址无效等 bind failure 会在构造阶段 fail fast；自定义 listener 若在首次 accept startup boundary 立即失败，`StartAsync` 会直接传播该异常。`WaitForShutdownAsync(ct)` 不发起停止，`ct` 只取消当前 waiter；正常 lifetime 只能由显式 `StopAsync` 或不可恢复的 Server-owned runtime failure 终止。

健康检查名称默认是 `sharplink_server` 和 `sharplink_remote`，tag 为 `ready`。Server readiness 表示接收路径已启动；remote readiness 通过协议健康检查表示远端可用，不等同于 Client 的多 endpoint topology readiness，也不保证某个具体业务依赖健康。

### 自动服务注册

Generator 为 `[RpcService]` 产生 Manifest，并在引用它的应用编译中生成确定性的静态 bootstrap。应用模块初始化会先执行这些 assembly-owned bootstrap，随后 Server `Build()` 获取 immutable snapshot，并按 contract id 注册服务。因此 Server 到 Service 的普通 `ProjectReference` 足以注册服务，不需要 marker type、`Assembly.Load`、输出目录扫描或手动 `RegisterAssembly`；Service 实现仍可为 `internal`，该路径兼容 trimming/NativeAOT。默认自动暴露当前 Manifest 中的服务；可用：

- `DisableAutomaticServiceRegistration()`
- `EnableService<TContract>()`
- `ExcludeService<TContract>()`
- `ReplaceService<TContract>(instance)`
- `ReplaceService<TContract>(factory, lifetime)`

服务端用 `AddService<TContract>(instance)` 显式注册实例时，会同时关闭自动服务注册。`ReplaceService` 保留当前自动注册设置。同一契约多次显式注册时使用最后指定的实例或工厂。

**排除与显式注册冲突时，构建失败。** 同一个契约既通过 `ExcludeService<TContract>()` 排除，又通过 `AddService` 或 `ReplaceService` 注册，无论调用顺序如何，即使分散在不同的 `AddSharpLinkServer` 回调中，`Build()` 都会在创建服务前抛出包含契约名的 `InvalidOperationException`。要保留显式注册，在最后一次排除之后调用 `EnableService<TContract>()` 撤销该契约的排除。要保持排除，请移除该契约的显式注册。如果移除的是最后一处 `AddService`，请检查其他生成服务是否应当自动注册。只允许显式指定的服务时，调用 `DisableAutomaticServiceRegistration()`。

请在 `Build()` 前解决冲突。构建失败后需要新建构建器，框架会释放已接收的监听器，不调用服务工厂。调用方持有传入的实例，SharpLink 不负责释放。构建成功后，框架按配置的生命周期释放工厂创建的实例。

### DI 与 scope

`UseServiceProvider` 接受应用拥有的 provider。Server 不释放它，但会为 Connection/Call 生命周期创建和释放 scope。开启 `ValidateScopes` 有助于在启动时发现 singleton 捕获 scoped 依赖。

Hosted Server 的 provider 优先级为：启动前最后一次显式 `UseServiceProvider(...)` > Host 的 provider（仅在未显式配置时使用）。这同时适用于 `AddSharpLinkServer` 的配置回调和返回 builder 后的 fluent 配置。选中的 provider 独立负责所有业务服务依赖及 scope；缺少依赖时不会再向另一个 provider 回退。Hosting 自身的 readiness、日志和 `IHostApplicationLifetime` 仍由 Host 容器提供。无论启动成功、失败或停止，SharpLink 都不会释放应用或 Host 拥有的根 provider。

Service lifetime：

- Singleton：Server 实例共享，必须线程安全。
- Connection：每物理连接一个实例，断连后释放。
- Call：每次调用一个实例，开销最高，最易隔离。

### 优雅停止

停止顺序：停止接受新连接/调用，发送 GoAway，排空活动调用和流，关闭 session 与后台 loop，释放服务和 transport。强制超时后仍会清理 framework state，并通过指标/日志报告未完成调用。应用可通过 `WaitForShutdownAsync` 观察真实终态；不可恢复的 Server runtime/cleanup fault 会在 Server-owned cleanup 完成后由该等待传播。

### AnonymousPipe Hosting

`AddSharpLinkServer` 注册 `IAnonymousPipeAllocatorAccessor`。若最终配置的 Server transport 实现 `IAnonymousPipeAllocator`，accessor 会返回该 allocator；其他 transport 返回 `null`。配置既可以写在回调中，也可以在返回的 builder 上链式追加。启动前和启动后首次解析 accessor 均可访问同一 allocator；accessor 从 Builder 冻结后的同一 transport 快照捕获引用；与启动竞争的首次配置若先完成，会同时进入构建与 accessor，若 Build 先冻结则配置以 consumed 异常失败。accessor 不拥有 transport，关闭和构建失败时的释放仍由 Server 或构建事务负责。不要把 allocator 或 offer 暴露给不可信调用方。

完整用法见 `demo/HostApplication`。
