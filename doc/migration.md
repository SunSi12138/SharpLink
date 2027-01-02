# SharpLink 迁移指南

## 从 4.x 升级到 5.0

1. 删除应用项目中的 `SharpLink.Client`、`SharpLink.Server` 包引用，改用 `SharpLink.Core` 5.0.0。两个实现程序集随同一应用包分发。纯契约项目继续只安装同版 `SharpLink.Sdk`。选择性加入 Hosting、Schema、Emit、JSON-RPC 或 QUIC。
2. 清理旧的生成输出，以 Generated API 7 重新编译全部契约、服务、动态模块和宿主。核对[候选 API 变更清单](../eng/public-api/4.1.0-to-5.0.0.removals.json)。
3. 按[快速开始](getting-started.md)创建 `SharpLinkNode`，为每个端点配置身份策略。调用 `CreateServiceAsync` 显式发布实例，保留句柄，用会话代理访问远端。发现还需显式开放 `AllowDiscovery`。
4. 使用新端口和独立路由发布 Protocol v4 节点。验证业务调用、流、认证和排空后再迁移流量。4.x 端点和生成物不能加入 5.0 节点。回退时按归档摘要恢复整套应用、契约、插件和配置。重新建立连接并核对认证主体、租户和新会话，再切回流量并排空退出另一组。参见[独立端点与整组回退演练](../eng/rollout/README.md)。
5. 使用 `await session.InitiateGoAwayAsync(ct)` 排空节点会话。[Protocol v4](rfc/5.0/RFC-507-wire.md) 的两个方向各自从 1 编号，`GoAway` 只携带本方向最后接收的请求编号。删除自定义关闭原因和消息参数。通过共享的 `IPeerSession` 接口调用节点时保留默认原因和空值消息，否则节点拒绝启动排空。传入已取消的令牌不会启动排空。排空开始后取消令牌只会结束当前等待，再次调用可继续等待。

## 从 4.0 升级到 4.1

**4.x 的兼容基线是 4.1.0。** 4.0 不在后续版本的兼容承诺内。以下混跑说明只适用于已发布的 4.0.0 与 4.1.0 之间的过渡。

4.1.0 改变了公共 .NET API。升级时先调整应用代码，将同一进程中的 SharpLink 包统一到 4.1.0，再重建契约、代理、插件与宿主。下表列出常见调用的替换方式。[按程序集和声明类型列出的完整变更](../eng/public-api/4.0.0-to-4.1.0.removals.json)可用于核对自定义组件。

### 应用代码

| 原有调用 | 4.1 写法 |
| --- | --- |
| 直接构造客户端、多集群或服务端 Builder | 调用对应类型的 `Create()`。只需传递构建函数时，可用 `Func<ISharpLinkServer>` 代替 `ISharpLinkServerBuilder` |
| `UseEndpoint(endpoint, factory)` | 调用 `UseEndpoints([endpoint], factory)`，多个地址传同一组端点 |
| `new DelegateSharpLinkEndpointResolver(resolve, interval)` | 指定轮询间隔时改用 `new DelegateSharpLinkEndpointResolver(resolve, pollingInterval: interval)`。连续监听仍传入 `watch` 委托。省略它或传 `null` 时使用轮询 |
| `ListenOn(address)` / `ListenOnLoopback()` / `ListenOnAnyAddress()` | 用 `UseTcp(port)` 监听环回。其他地址用 `UseTcp(port, address)`。自行提供 `SocketServerTransportListener` 时，构造时传入最终地址，避免再次绑定端口。跨主机使用 [TLS](security.md) |
| `UseTcp(port, address).UseTls(tlsOptions, timeout)` | 改用 `UseTcp(port, tlsOptions, address, tlsHandshakeTimeout: timeout)`。监听环回时可省略 `address`。外部 `SocketServerTransportListener` 在构造时传入 `tlsOptions` 和 `tlsHandshakeTimeout`，不能对已创建的明文监听器追加 TLS |
| 同时排除和显式注册同一服务 | `Build()` 会拒绝冲突的配置。要启用该契约，调用 `EnableService<TContract>()` 撤销排除。要排除它，移除相应的注册。如果移除最后一处 `AddService` 后仍需限制为显式注册，调用 `DisableAutomaticServiceRegistration()`。请在[构建之前](hosting-and-services.md#自动服务注册)处理冲突 |
| `UpdateRetryPolicy(options)` | 内置重试改为 `UpdateRetry(options)`。自定义策略仍用 `UpdateRetryPolicy(policy)` 或 `UpdateRetryPolicy(policy, limits)`。同时实现两个接口的对象也按所选方法确定角色。实现 `ISharpLinkClientRetryControl` 的第三方客户端请同步更名 |
| `UseRetry(policy)` | 自定义策略用 `UseRetryPolicy(policy)`。内置重试用 `UseRetry()` 或传入配置委托。`UseRetry(null)` 也会启用内置策略。按条件启用时，请把整个调用放在条件分支内。反向调用用 `UsePeerRetry()` 或传入配置委托 |
| `OnPeerConnected(Action<IPeerSession>)` | 同步通知在末尾返回 `ValueTask.CompletedTask`。返回 `ValueTask` 的方法可直接传入。若 `RegisterAsync` 返回 `Task`，原来的 `peer => RegisterAsync(peer)` 会丢弃任务。改用 `OnPeerConnected(async peer => await RegisterAsync(peer))`，让监听端等待通知并处理失败 |
| `GetClusterRuntimeState(key)` 和 `GetClusterReadiness(key)` | 先检查 `TryGetClusterStatus(key, out var status)`。返回 `true` 时读取 `status.RuntimeState` 与 `status.Readiness`，找不到集群时返回 `false` |
| `PublishDesiredSessionAsync` | 等待 `TryPublishDesiredSessionAsync`，成功后读取 `Snapshot`，否则检查 `FailureCode`。参数无效、调用方取消仍会抛出异常 |
| `RpcSessionFlushOptions` | 要沿用旧的显式 `Default`，调用 `UseRpcSessionFlush(16 * 1024, TimeSpan.FromMilliseconds(1))`。省略配置时，运行时按配置档选择策略，不启用显式定时批处理。字节阈值和最大延迟都必须为正，构建器和在线更新都会验证 |
| 在 Abstractions 中引用 `SharpLinkContractSchema`、`Schema*Descriptor` 或校验选项 | 添加 `SharpLink.Schema` 包并导入 `SharpLink.Schema`。只声明契约和 `[SharpLinkDiscoverable]` 的项目仍可只引用 SDK |
| `SharpLinkServerInvocationContext.ConnectionId` | 读取继承的 `SessionId`。认证和准入上下文自己的 `ConnectionId` 不变 |
| 预分配 JSON-RPC 回调 ID | 通过网关发起回调。网关统一分配并匹配回调 ID |

原先把无参 `UseRetry` 或双参数 `AddCluster` 作为方法组传给委托的地方，改用 lambda 显式调用，例如 `Func<SharpLinkClientBuilder> enable = () => builder.UseRetry();`。直接调用仍可省略配置委托。

`SharpLinkMultiClusterClientBuilder.Configure` 在回调正常返回时保存一份配置副本。请在回调内完成修改。后续调整时再次调用 `Configure`，不要修改此前回调留下的引用。开始构建后或释放后，构建器将拒绝继续设置选项。预检失败并恢复可编辑状态后可以重试。

如果在配置阶段创建了传输资源，请用 `using` 保留构建器直到构建完成。注册 [Generic Host](hosting-and-services.md) 时，作用域要覆盖宿主启动。宿主从未启动时，容器可能根本没有创建负责清理的托管服务。释放构建器只回收尚未交付的资源。

### 可选能力与自定义端点

普通业务调用仍用 `client.GetProxy<T>()`。动态加载程序集、读取运行时配置或修改拦截器时，先检查端点是否提供对应能力。自定义包装器只实现它实际支持的接口。例如，需要在服务端注册动态模块时，可以这样验证能力。

```csharp
using System.Reflection;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;

static SharpLinkAssemblyRegistrationResult Register(ISharpLinkServer server, Assembly assembly)
{
    if (server is not ISharpLinkAssemblyRegistry modules)
        throw new NotSupportedException("This server does not support dynamic modules.");

    return modules.RegisterAssembly(assembly);
}
```

- `ISharpLinkAssemblyRegistry` 位于 `SharpLink.Abstractions.Capabilities`。客户端和服务端都可以提供。多集群仍按集群键管理程序集。外部实现用 `SharpLinkAssemblyRegistrationResult.Success()` 报告发布成功，用 `Failure(error)` 返回拒绝原因。
- 在同一命名空间中，通过 `ISharpLinkTypedInterceptorRegistryProvider.TypedInterceptors` 获取现有注册表。只含 Around 的整链可通过两端共用的 `ISharpLinkInterceptorReplacementControl.TryReplaceInterceptors` 替换。含请求、响应转换或逐消息钩子的链要用注册表的 `Replace(registrations)`。只更新一个注册并保留 ID 时用 `Replace(id, registration)`。端点关闭后仍可读快照，直接编辑会失败。
- 客户端的重连、心跳、超时、重试、准入及熔断快照通过各自的 `ISharpLinkClient…Control` 能力读取。连接池容量用 `SharpLink.Client.ISharpLinkClientConnectionPoolSizingControl`，端点选择策略用 `TryGetEndpointSelectionPolicySnapshot`。服务端期望配置从 `ISharpLinkServerDesiredSessionControl.DesiredSession` 读取。两端读取遥测详情和发送刷新快照时，分别检查 `ISharpLinkTelemetryDetailControl` 与 `SharpLink.Runtime.ISharpLinkRpcSessionFlushControl`。
- 手写 Stub 在 `TryPrepareMethod` 返回的完整描述符中声明 `ContractId`、`MethodId` 和方法特征。移除 `IRpcStub.InterfaceHash`。读取 `RpcMethodDescriptor` 的具名属性，旧的九项和十项解构均遗漏取消能力。查找生成 Codec 时向 `RpcGeneratedCodecResolver.GetProvider` 传入契约所属程序集。
- 自行封装 ACK 时，用 `SharpLinkNoResponse` 代替中间占位字节，调用 `ReadCompletionAsync` 和 `WriteCompletionAsync`。手写服务端 Stub 若需要拦截响应消息，使用本次调用的 `entryDeadline.InterceptResponseMessages(source, in method, cancellationToken)`。
- 内建多集群协调器仍会读取生成的路由目录。外部工具不再能枚举整个进程的目录，需要自行持有路由声明或清单。

### 分批部署

两版使用 Protocol v3 和 Generated API 6。保留原有契约和线格式的生成代理可分批升级。先在少量实例上验证双向调用、发现权限、重连和在途流排空。使用动态 Schema 视图时先升级服务端，再启用 4.1 的精确绑定。

| 使用场景 | 升级与回滚要点 |
| --- | --- |
| 4.0 和 4.1 混跑 | [握手](protocol-v3.md)只启用双方支持的可选能力。旧端仍使用原有的 Schema 和 GoAway 布局。保持兼容模式，等两端都升级后再要求[严格可移植模式](portable-wire-profile.md)。 |
| 跨语言数据 | 新契约可使用 [PortableTimestamp 和 PortableUuid](portable-scalars.md)。改动原契约的字段类型会改变线格式，需并行提供旧契约，直到旧调用方全部退出。 |
| 大量契约 | 双方启用有序补绑窗口时，普通 TCP、TLS 或 UDS 连接可在就绪前成批补绑。混合版本沿用串行方式。仅在所有目标都能接收更大握手帧时才提高 [`KnownPeerHandshakeFramePayloadBytes`](limits-and-tuning.md)。 |
| 多连接均衡 | 启用 `BalancePreparedEndpoints` 并按需绑定时，在握手中已获同一契约授权的新连接就绪后可直接参与选路。严格代理和手动 `PrepareAsync` 的代理保留原准备快照。 |
| 连接替换 | [WaitForReconnect](client-reconnect-policy.md#等待替代连接) 默认关闭。启用后，自动绑定等待替代连接也消耗原始调用预算。已发送的请求和已打开的流不会迁移。 |
| 双向调用 | [协商成功的 Peer](peer-rpc.md) 默认将剩余时间用于重入调用。需要单独计算调用超时时，在相应端点设置 `UsePeerDeadlinePropagation(false)`。取消令牌和元数据仍需显式传递。 |
| 多端点进程 | [共享运行时](shared-runtime-context.md)由应用或宿主容器管理。先停用所有使用它的端点，再释放共享资源。未指定上下文的端点保持各自独立。 |
| 同连接灰度 | [候选注册](generation-lifecycle.md)会检查新服务能否读旧请求、旧调用方能否读新响应。即使方法签名没有变化，也要核对嵌套字段和集合元素的可空性。 |
| 动态契约发现 | 短名与全局命名空间中的同名契约冲突时，请改用契约 ID。向动态客户端传入不可变数组时，用 [`{"$default":true}`](schema-dynamic-client.md#区分不可变数组的默认值和空值) 表示默认值，空数组仍使用 `[]`，空字节序列使用空的 Base64 字符串。 |
| 动态调用 | 可继续使用[解释型客户端](schema-dynamic-client.md)。[Emit](dynamic-client-emit.md) 是独立的 JIT 扩展，NativeAOT 项目保留解释型路径。 |
| JSON-RPC | 升级使用标准输入输出的工具时，检查[自省授权](json-rpc.md)。4.1 默认拒绝匿名自省。若操作系统已限制管道两端，可显式设定 `TrustStdioForSchemaIntrospection = true`。网络入口的认证要求保持不变。 |

**长流和滚动停机。** 混跑期间，先从服务发现摘除待停实例，停止向相关连接发起新调用、按需补绑、库存查询和版本协调。等在途控制操作与业务流结束，核对已启动的换代结果后再停机。可以提前准备要用的契约。4.0 服务端可能拒绝在停机边界到达的补绑请求，4.0 客户端也可能在补绑超时后关闭连接。若[版本审批](coordinated-version-change.md)尚未结束，任一端仍在用 4.0 时，停机也可能在宽限期内中断同一物理连接上的其他流。双方升级到 4.1 后，[排空期的回执处理](limits-and-tuning.md)会隔离这些控制操作。网络中断或超出优雅停机时限仍可能终止流。

回滚时，先停止使用依赖新契约或必需能力的流量，撤销两端的严格模式要求。等新调用和在途流排空后，按端点恢复完整的 4.0 应用、配置和插件。保留新建的契约版本供仍在访问它的实例使用，待这些调用方回退后再撤下。

## 从 3.x 升级到 4.0

**3.x 和 4.0 需要分组部署。** 先在独立地址上部署一组 4.0 客户端和服务端，再把业务流量逐步切到新组。保留原来的 3.x 组用于回滚。4.0 的同连接双代灰度适用于已经运行 4.0 的服务，不能用来跨越这次主版本升级。

### 先更新依赖并重新生成

| 检查项 | 3.x | 4.0 |
| --- | --- | --- |
| 客户端 Builder | `SharpClientBuilder` | `SharpLinkClientBuilder` |
| 进程内生成代码 | Generated API 5 | Generated API 6，精确标识 `sharplink-4.0-api6-route64-schema-v1` |
| 连接协议 | Protocol v2 | Protocol v3，major 3、minor 0 |
| 普通请求的路由前缀 | 绑定 ID 和方法 ID，共 16 字节 | 会话内的 8 字节 `RpcRouteId` |
| 生成代理 | 先显式 `PrepareAsync` | 默认按需绑定，可提前声明或要求显式准备 |

1. 将同一应用使用的 `SharpLink.Sdk`、Client、Server、Hosting、Runtime、Abstractions 和序列化扩展统一到匹配的 4.0 版本。纯契约项目仍可只引用 `SharpLink.Sdk`，由 SDK 引入生成器。检查集中包版本、锁文件和插件自己的依赖。
2. 清理契约、服务、宿主及插件项目旧的 `bin`、`obj`、缓存生成源码和发布输出。先重建契约和 Codec，再重新生成并构建所有代理、Stub、服务和插件。单独发布的插件、裁剪或 NativeAOT 应用也要重新发布。无法重建的组件继续留在 3.x 组。
3. 手写 Manifest、Stub、契约通道和测试替身的项目检查 `using SharpLink.Abstractions.Generated;`。生成器专用类型如 `IRpcContractChannel`、`IRpcStub`、`IRpcGeneratedServerBridge`、`IRpcSizedCodec<T>` 和 Manifest 描述符已移到该命名空间。定位特性使用 `SharpLinkGeneratedManifestVersions.Api`、`.Protocol` 和 `.AbiIdentity`。手写方法描述符需提供与生成器一致、包含 Codec 身份的 `SignatureHash` 才能跨程序集指纹校验。
4. 启动或注册时报 `IncompatibleManifest`，检查实际加载路径、程序集加载上下文和生成器版本。运行时在构造 Manifest 前检查生成代码身份。修改旧程序集的版本标记无法更新它的调用约定。

**每条连接的两端都要使用同一主版本。** v2 和 v3 混连时会在握手阶段被拒绝，没有回退协商。旧的 `ProtocolV2FrameParser`、`ProtocolV2PayloadCodec` 已收为内部实现。自定义传输继续实现 `ITransportConnection`，由运行时处理帧。可选的 `IVectoredWriteTransport` 提交分段缓冲。`IMultiLaneTransport` 按优先级接收单帧或连续同级帧，须保证对端 `Input` 跨车道仍按提交顺序交付，未实现重排的独立传输流不应声明该能力。同一条流的 `StreamComplete` 必须排在该流的 `StreamData` 之后，保持同一 FIFO 顺序。重连后重新绑定，不要持久化或跨会话复用路由 ID。

### 检查高级扩展的命名空间

普通代理继续导入 `SharpLink.Abstractions`。编写以下扩展的项目按需增加导入。

| 使用场景 | 4.0 命名空间 | 迁移须知 |
| --- | --- | --- |
| 手写通道和代理包装 | `SharpLink.Abstractions.Generated` | `RuntimeContext`、`GetLocalContract` 和 `CreateContractChannel` 改为 C# 14 扩展。自定义客户端需要实现或转发 `ISharpLinkLocalContractBinding`。 |
| 灰度路由、库存和版本协调 | `SharpLink.Abstractions.Versioning` | 更新路由器、版本声明与参与者类型的导入。 |
| 实现或检测可选能力 | `SharpLink.Abstractions.Capabilities` | 更新客户端与服务端控制、拓扑和远端契约就绪、拦截器注册表提供者等接口的导入。常用扩展方法保留原有调用方式。 |

### 替换 Builder 和代理调用

同时更新依赖注入配置、扩展方法、自定义工厂和多集群子客户端配置中使用的 `SharpClientBuilder` 类型。服务端和多集群 Builder 仍叫 `SharpLinkServerBuilder`、`SharpLinkMultiClusterClientBuilder`。客户端继续显式选择 `UseRequestTimeout(...)` 或 `DisableRequestTimeout()`。

下例假设已有生成契约 `IOrders`、`IAudit` 和取消令牌 `ct`。3.x 的调用方通常先准备代理。

```csharp
await using var client = SharpClientBuilder.Create()
    .UseTcp("127.0.0.1", 7300)
    .UseRequestTimeout(TimeSpan.FromSeconds(5))
    .Build();
await client.ConnectAsync(ct);
var proxy = client.CreateProxy<IOrders>();
await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
var order = await proxy.Service.FindAsync(42, ct);
```

4.0 可以在建连时要求订单服务可用，把审计服务声明为可选。下例连接到独立的 4.0 端口。

```csharp
using SharpLink.Client;

await using var client = SharpLinkClientBuilder.Create()
    .UseTcp("127.0.0.1", 7400)
    .UseRequestTimeout(TimeSpan.FromSeconds(5))
    .RequireContract<IOrders>()
    .RegisterContract<IAudit>()
    .Build();
await client.ConnectAsync(ct);
var orders = client.GetProxy<IOrders>();
var order = await orders.FindAsync(42, ct);
```

- **启动时必须可用**。每条物理连接进入 Ready 前都要满足 `RequireContract<T>()`。必需服务缺失或不兼容时，连接失败并报告 `FailedPrecondition`。重复调用 `RegisterContract<T>()` 不会降低已有的必需等级。
- **按需使用**。`RegisterContract<T>()` 尝试提前绑定，可选服务缺失不阻止连接就绪。没有显式声明时，客户端默认尝试绑定本地具有有效指纹的静态契约。显式声明后，握手以声明列表为准。受 `MaxHandshakeBindEntries`（默认 256）和帧大小限制，超出的声明可能在连接就绪前另外发送 Bind。未提前绑定的代理默认在首次远端调用时绑定，首次调用的期限要计入这段等待。
- **保留显式准备**。带元数据、端点均衡或预热要求的代码可继续使用 `CreateProxy<T>(options)`、`PrepareAsync` 和 `.Service`。需要在缺少可用路由时直接拒绝远端调用，就设置 `new RpcProxyOptions { RequireExplicitPreparation = true }`。同一本地注册、相同选择模式的代理共享准备结果。普通代理默认固定一条连接，跨已准备连接均衡需设置 `BalancePreparedEndpoints`。
- **等待精确版本**。`WaitForRemoteContractAsync` 仍按指定的程序集哈希等待。要在一个超时预算内等待多项契约并准备路由，可调用 `await client.WaitForContractsReadyAsync([typeof(IOrders), typeof(IAudit)], timeout, ct)`。这会等待列表中的所有契约，包含原先声明为可选的服务。

### 合并拦截器注册

客户端和服务端统一使用 `SharpLink.Abstractions.ISharpLinkInterceptor`。按原有执行顺序重新注册，检查旧代码中的短路、异常处理和流元素转换。

| 3.x 用法 | 4.0 改法 |
| --- | --- |
| `ISharpLinkClientInterceptor`、`ISharpLinkServerInterceptor`、`ISharpLinkUnaryInterceptor` | 实现泛型 `InvokeAsync<TRequest, TResponse>`，通过 `context.Method`、`context.Call` 和 `context.CancellationToken` 读取本次调用 |
| `AddUnaryInterceptor`、`AddTypedInterceptor` | `builder.AddInterceptor(interceptor)` |
| `ISharpLinkRequestInterceptor`、`AddRequestInterceptor` | 实现 `OnRequest<TRequest>`，用 `AddInterceptor(SharpLinkInterceptorRegistration.Request(interceptor))` 注册 |
| `ISharpLinkResponseInterceptor`、`AddResponseInterceptor` | 实现 `OnResponse<TResponse>`，用 `AddInterceptor(SharpLinkInterceptorRegistration.Response(interceptor))` 注册 |
| `ISharpLinkRequestInterceptor<T>`、`ISharpLinkResponseInterceptor<T>`、`ISharpLinkInterceptor<TRequest, TResponse>` | 将原方法作为委托传给 `Request<T>`、`Response<T>` 或 `Around<TRequest, TResponse>` |
| `ISharpLinkInterceptorForRequest<T>`、`ISharpLinkInterceptorForResponse<T>` | 实现 `ISharpLinkInterceptor`，通过 `AroundRequest<T>` 或 `AroundResponse<T>` 限定匹配类型 |
| `AddTypedInterceptorRegistration(registration)` | `AddInterceptor(registration)`，逐条流元素使用 `RequestMessages` 或 `ResponseMessages` |

旧拦截器如果只处理 Unary，请在 `InvokeAsync` 中检查 `context.Method.Kind`，对其他调用直接转交 `next`。这样可以避免把只适用于单次请求响应的处理逻辑带到流式调用中。

例如，把 3.x 的 `builder.AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration.Request<string>(...))` 改为下面的注册。这个转换仅匹配请求类型恰好为 `string` 的方法。

```csharp
using SharpLink.Abstractions;

builder.AddInterceptor(SharpLinkInterceptorRegistration.Request<string>(
    static (value, context) => value.Trim()));
```

需要在下游调用前后执行逻辑时，在 `InvokeAsync` 中返回或等待 `next.InvokeAsync(request)`，最多调用一次。短路时直接返回本地结果。ACK 和 OneWay 使用 `SharpLinkNoResponse`，OneWay 本地完成不证明对端执行成功。输出流返回的枚举对象仍需消费或释放，拿到对象时流可能尚未结束。

### 检查运行时更新的结果

把 3.x 的 `client.TryUpdateRequestTimeout(timeout)` 改为 `client.UpdateRequestTimeout(timeout)`，继续检查结构化结果。对 `TryUpdateRetryPolicy` 和 `TryUpdateHeartbeat` 做同样迁移。旧的服务端 `UpdateCallCapacity` 和 `UpdateAdmissionControl` 等方法名称不变，4.0 会返回发布结果。忽略返回值的旧语句可能仍能编译，但会漏掉发布被拒绝的情况。

```csharp
var result = client.UpdateRequestTimeout(TimeSpan.FromSeconds(3));
if (!result.Succeeded)
{
    Console.Error.WriteLine($"{result.FailureCode} {result.Message}");
    return;
}
```

按 `SharpLink.SharpLinkRuntimeConfigurationUpdateResult` 的 `FailureCode` 分支，`Message` 只作诊断。遇到 `PublicationConflict` 先重读当前配置再决定是否重试，遇到 `LifecycleClosed` 就停止向该实例发布。参数无效、取消及内部故障仍可能抛异常。只迁移对应的配置接口，保留独立操作的名称，例如 `TryReplaceInterceptors`。

`TryReplaceInterceptors` 会替换整张注册表，新链的每一项都按 `Around` 注册。已有的请求和响应转换、逐条流消息处理也会移除。如需保留这些阶段，请用拦截器注册表的 `Replace` 一次提交完整的有序注册列表。

### 按需启用 Peer 回调

单向调用无需开放反向服务。需要回调时，拨号端额外引用 `SharpLink.Server` 包，在 `SharpLink.Client` 命名空间使用 Builder 扩展。下例中 `dialer` 和 `listener` 是已配置传输、正向认证及超时策略的 Builder，`verifyListener` 校验监听端凭据，`listenerCredentials` 提供该凭据。

```csharp
dialer.AddService<IOrderEvents>(events)
    .UsePeerAuthenticator(verifyListener);

listener.EnablePeerRpc()
    .AddService<IOrders>(ordersService)
    .UsePeerAuthenticator(listenerCredentials)
    .OnPeerConnected(peer =>
    {
        Console.WriteLine(peer.SessionId);
        return ValueTask.CompletedTask;
    });
```

启用 Peer 或使用监听端的 `AddService` 会关闭自动服务注册。逐一列出允许调用的服务，并由应用负责释放传入的实例。正反向认证和授权分别配置。不要把正向调用的身份或权限直接授予回调。可用 `UsePeerAdmissionControl` 和 `AddPeerInterceptor` 限制拨号端接收的反向调用。

当双向会话已注册，监听端可按本次调用的 `sessionId` 精确定位回调对象。

```csharp
if (server.Peers.TryGetSessionById(sessionId, out var peer) && peer is not null)
{
    var eventsProxy = peer.GetProxy<IOrderEvents>();
    await eventsProxy.ChangedAsync(42, ct);
}
```

按已认证身份选取连接使用 `server.Peers.TryGetSession(peerId, out var peer)`。同一身份可以有多条连接，要求回到原连接时使用 `TryGetSessionById`。断开后旧代理失效，重新获取会话并检查授权。回调中避免持有对端重入时需要的锁。

### 按需开放契约自省

现有强类型应用无需开启自省。要让工具读取契约描述，可在契约接口上标注 `[SharpLinkDiscoverable]` 并重新生成，在服务端调用 `EnableSchemaIntrospection`，同时配置 `Authorize` 和契约白名单。使用 `Allow<TContract>()` 限定当前类型，或使用 `Allow(contractId)` 随契约 ID 指向当前注册代次。后者会影响后续替换，需确认新版本也允许公开。

客户端的 `ListSchemasAsync`、`GetSchemaAsync` 需要有效认证和查询授权。接口返回纯数据，业务调用仍需单独授权。不要从对端下载、加载或执行 DLL。需要 HTTP、WebSocket 或标准输入输出上的 JSON-RPC 时，单独配置 `SharpLink.Interop.JsonRpc`，原生 TCP 监听端口不会自动接受 JSON 请求。

### 在 4.x 内灰度替换动态服务

在相同契约 ID 下，旧调用方声明的方法 ID 和签名哈希都匹配时，新服务可以增加方法。已生成的签名包含载荷 Codec 身份。删除方法、改变调用形态或更改原有 DTO 的位置编码不能靠灰度兼容。需要改变数据布局时，引入新 DTO 和新方法，或显式设计兼容 Codec 并重新生成。

从 4.1 起，若契约和服务分开部署，服务端可先保留 R1 的纯契约程序集，再通过 `server is ISharpLinkAssemblyRegistry modules` 取得能力，调用 `modules.RegisterAssembly(candidateContracts)` 注册 R2 的纯契约程序集。两者使用不同的程序集指纹。让候选服务在自己的加载上下文中解析到 R2 契约，再用下列步骤发布服务。单独注册契约不会改变已有服务的路由。重复加载同一指纹仍会返回 `ContractConflict`。共享契约删除方法或改变方法签名时，注册会返回 `MethodConflict`，可通过 `Error.MethodId` 和 `Error.MethodName` 定位。

例如，R2 为同一接口新增批量方法后，旧代理仍只能使用原有方法，R2 代理可以同时调用原方法和批量方法。两套服务分别释放时，先注销对应服务程序集，待依赖方释放后再注销其契约程序集。可参考[跨指纹演进测试](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.ContractEvolution.cs)。

以下步骤针对已注册的动态服务程序集，使用 `SharpLink.Server` 和 `SharpLink.Client` 命名空间中的扩展方法。新实现来自本地可信部署，服务依赖必须仍可解析。同一个服务组只能同时保留主代和一个候选代。普通 `ReplaceAssemblyAsync` 仍会在发布时开始排空原代。

1. 服务端调用 `var staged = await server.StageCanaryAsync(primary, candidate);`。检查 `staged.Succeeded` 和 `staged.Error`。成功后现有主代路由继续可用，新代出现在版本清单中。
2. 客户端先准备原有代理，再在同一已认证连接上绑定候选代。下例的 `contractId` 来自该服务在 `client.GetLocalVersionInventory().Registrations` 中的 `ContractId`。有多条 Ready 连接时，用 `GetVersionConnections()` 选择连接并给每次控制操作传入相同的 `connection` 参数。

   ```csharp
   var router = new SharpLinkWeightedGenerationRouter();
   if (!await client.PrepareCanaryAsync(contractId, router, ct))
       return;

   router.CanaryWeightPercent = 10;
   ```

3. 观察错误率、延迟和在途流，再把权重调到 50、100。需要回滚时调用 `router.RollbackToPrimary()`，后续请求立即在本地选择主代，已经发出的请求继续使用原代。也可实现 `ISharpLinkGenerationRouter.UseCanary`，按元数据或本地健康信号选择。
4. 确认各连接可以放弃旧代后，逐一检查 `await client.PromoteCanaryAsync(contractId, ct)` 的返回值。在服务端调用并等待 `await modules.UnregisterAssemblyAsync(primary, gracefulTimeout, ct)`。使用正的宽限期，为已经到达旧代的排队请求和执行中的调用留出排空时间。检查 `ReferencesReleased`、`RemainingCalls` 和 `RemainingStreams`，释放应用持有的旧实例、类型及程序集引用后，再卸载可回收的加载上下文。
5. 若决定放弃候选，在提升前将流量回滚，逐一调用并检查 `DiscardCanaryAsync`，再在服务端注销 `candidate`。提升或撤销旧代路由后，仅调整权重已无法恢复旧实现。

晋升和撤销会发送旧授权释放通知，返回时服务器可能还没收到它。如果要确认服务器已读取同一连接上先前发送的请求头及释放通知，在切换成功后、通知服务器注销前，使用原连接选择器等待 `await client.QueryPeerVersionInventoryAsync(connection, ct)` 成功。不要把重连后的查询当作原连接的确认。查询不等待业务执行完成。

4.1 服务端注销灰度组中的任一代时，立即拒绝新的旧代绑定和借用。释放通知在注销前或后到达都不会撤销已受理的灰度请求。排队和执行共用一个 `gracefulTimeout`。宽限期用尽，未获准入的请求不能再执行，运行中的调用收到取消请求。取消某个注销等待者不会中止已开始的退场操作。客户端取消、调用超时、断连以及普通模块的注销和替换仍沿用原规则。零宽限期会立即撤销旧代准入。

需要在目录变化时自动尝试绑定，可提前对已准备的契约调用 `client.WatchCanary(contractId, router)`。通知只触发本地策略下的后台尝试，必要时用显式准备核对结果。主代被撤销时，已经由本地授权并绑定的候选可以接管，故应在各调用方确认切流后才注销主代。同一程序集提供多个服务时要覆盖所有相关契约。使用这条灰度流程时，客户端无需调用 `JoinVersionChangeAsync`。

### 分组发布和回滚清单

- **隔离入口**。分开配置 3.x 和 4.0 的 TCP 端口、命名管道、共享内存名称或服务发现分组。检查负载均衡、重连列表、健康探测和备用地址，确保没有跨组回退。保留原有 TLS 证书校验、认证和授权配置。
- **切换前验证**。在新组验证必需契约、可选契约缺失、首次调用、取消、流结束和重连。使用 Peer 时另验反向认证失败及断线后旧代理失效。确认旧生成程序集被拒绝、跨组误连不能执行业务。
- **逐步切换**。按调用方或业务入口转移新流量，观察连接失败、绑定失败、错误率和延迟。保留旧组处理已接收的请求和流，直到排空并完成回滚观察。
- **回滚**。停止向新组分配请求，将业务入口切回完整的 3.x 客户端和服务端，排空 4.0 组。对结果未知的非幂等调用先核对业务状态，避免重复提交。

---

以下各节保留旧版本之间的迁移步骤。文中的包版本、协议和接口以各节标题所指版本为准。

## 从 3.2.0 升级到 3.3.0

同一进程内的 SharpLink 包一起更新至 3.3.0，再重新编译契约、代理和服务。3.3.0 保留现有公开调用方式，继续使用 Protocol v2 minor/floor 5/5、生成 API 5 和 `sharplink-3.0-api5-prepared-contract-v1`。使用相同契约和兼容协商选项的 3.0.0、3.1.0、3.2.0 对端可以分批升级。

- 客户端按需分配等待响应的槽页，空闲时回收多余页。`MaxPendingRequestsPerConnection` 的默认值仍是 65,536。
- 重新编译的 DTO 编解码器使用 3.3.0 的快照池 API。同一运行时上下文的默认预算为 1 MiB，设置 `MaxPooledDtoSnapshotBytes = 0` 可关闭复用。旧程序集沿用原有快照逻辑。[容量与保留策略](resource-capacity-and-retention.md) 说明了预算的计量范围。
- 现有 `CreateProxy`、`PrepareAsync` 调用可保留。要让新连接在初次准备成功后自动参与选路，请同时开启 `BalancePreparedEndpoints` 和 `AutoPrepareNewConnections`。单端点固定池可以将 `MaxConcurrentInitialConnections` 从默认的 1 调至 2–64。并行握手可能增加瞬时负载，按部署环境调节。[连接池和恢复](resilience.md) 提供了示例。

## 从 3.1.0 升级到 3.2.0

同一应用内的 SharpLink 包请一起更新到 3.2.0。重新构建契约、代理和服务，使用新的生成代码。已有 `CreateProxy` 和 `PrepareAsync` 调用可以保留。契约清单的生成器版本和清单指纹会更新，协议仍为 Protocol v2 minor/floor 5/5，生成代码仍使用 API 5 和 `sharplink-3.0-api5-prepared-contract-v1`。

重新生成代理后，任一输入流为 `null` 时，客户端会在发送请求或枚举其他输入流前拒绝调用。返回 `Task` 或 `ValueTask` 的方法在等待结果时报告 `ArgumentNullException`。双工流仍在首次读取时报告错误，已取消的调用或枚举优先报告取消。若要发送空流，请传入没有元素的异步序列。

分批部署时，3.2.0 可以与使用相同契约的 3.1.0、3.0.0 对端互通。先验证业务契约、协商能力和授权设置，再逐步更新客户端或服务端。2.0.3 仍需单独部署，迁移步骤见下文。

## 从 3.0.0 升级到 3.1.0

协议仍为 Protocol v2 minor/floor 5/5，生成代码仍使用 API 5 和精确标识 `sharplink-3.0-api5-prepared-contract-v1`。已准备代理的调用方式保持不变。升级时将同一应用内的 SharpLink 包一起更新到 3.1.0。每个应用使用自己那一批包，避免手工混装不同版本的 DLL。

分批部署时，可以先升级一端。先用实际契约验证连接、准备、调用和流关闭，再放量。发布门禁使用真实 3.0.0 和 3.1.0 包检查双向 RPC，并在独立宿主中检查原有生成程序集。应用自己的契约哈希、协商能力和授权约束仍然生效。涉及 2.x 的升级继续遵循下方隔离流程。

## 当前 3.0 边界

SharpLink 3.0 是破坏性 major 升级，不承诺与 2.0.3 的源代码、进程内二进制或跨版本 Client/Server 互操作兼容。同一进程内的 SharpLink 包须统一为匹配的 3.0 版本；删除旧 `bin/obj` 和缓存生成源码，重新生成、构建并部署全部契约、服务和插件程序集。原有 `Get` / `GetWithMetadata` 调用改用准备过的代理；相关输入流取消写法见 [3.0 调用与输入流迁移](rpc-channel-3.0-migration.md)。

**分组切换与回滚**：将 2.x 和 3.0 的客户端、服务端分别部署在独立的路由组中，每组只连接同版本的对端。保留 2.x 组，验证 3.0 组后再逐步将新流量切过去，让旧组的在途调用和流自然排空。需要回滚时，将流量整组切回原来的 2.x 客户端和服务端，不要只回退一端或跨主版本混连。

**从 2.x 迁移启动配置时，先改这四处：**

- **Builder 子类**：`SharpClientBuilder`、`SharpLinkServerBuilder` 已是 `sealed`。把子类中的配置改成接收 Builder 的方法或扩展方法；需要持有状态时，用组合代替继承。4.1 使用具体的 `SharpLinkServerBuilder` 或构建委托。
- **Server 监听地址**：普通 TCP 改用 `server.UseTcp(port, IPAddress.Parse(ip))`；TLS 改用 `server.UseTcp(port, tlsOptions, IPAddress.Parse(ip))`。原有 backlog 和 TLS 握手超时可照传。Client 的 `UseTcp(ip, port, …)` 仍接受字符串。
- **日志**：应用显式调用 `UseLoggerFactory`；若使用 Host 默认日志，则交给 Hosting，不再调用 `UseLoggerFactoryIfUnset`。见[多集群与 Host 的优先级](3.0-builder-logger-migration.md)。
- **自定义序列化**：移除 Server 的 `UseSerializer` 和独立 RuntimeContext Builder 的 `AddCodec` / `UseCodecResolver`。RPC 契约改用编译期 `[RpcCodec(typeof(MyCodec))]` 或 Codec/Adapter 策略绑定并重新生成；仅在应用内独立序列化时，可直接持有和使用自己的 `IRpcCodec<T>`。见[生成式 Codec 与 UnsafeBlit 迁移](unsafe-blit-3.0-migration.md)。
- **旧 Codec 大小计算开关**：移除了公开的 `RpcGeneratedCodecSizing.IsSuppressed/Enter/Exit`。当前生成器不调用它，正常生成的 codec 不需要替换调用；重新生成即可。手写 codec 若只借它传递自己的嵌套开关，改成该 codec 自己拥有的状态，或显式传给内部调用。要复用框架的精确大小路径，继续使用 `IRpcSizedCodec<T>` 的 snapshot overload，把同一个 snapshot 传给 `SerializeSized` 并在 `finally` 里 `ReleaseSnapshot`；不需要全局或线程静态开关。

3.0 移除了 `SharpLink.Sdk.dll` 中 20 条旧类型转发。契约类型仍在 `SharpLink.Abstractions.dll`，C# 命名空间（包括 `SharpLink.Sdk`）不变；纯契约项目仍只需引用 `SharpLink.Sdk` 包，它会传递引入 Abstractions。若反射、配置或持久化数据使用了旧的程序集限定名，例如 `SharpLink.Sdk.IService, SharpLink.Sdk`，请改为 `SharpLink.Sdk.IService, SharpLink.Abstractions`。不能重编译且依赖旧程序集身份的插件需继续使用匹配的 2.x 环境。

当前 Generated ABI 是 **API 5**，要求精确 identity `sharplink-3.0-api5-prepared-contract-v1`。契约清单的 JSON 格式仍为 **Manifest 2**，不会随 ABI 升为 5。API 3、API 4 和精确 identity 不匹配的程序集会在 Manifest 构造或发布前被拒绝；不能只比较整数 API 号。手写 locator 应使用当前 `SharpLinkGeneratedManifestVersions` 常量。自行实现生成接口的项目见[手写 Manifest 或 Stub 迁移到 API 5](rpc-channel-3.0-migration.md#手写-manifest-或-stub-迁移到-api-5)。

Generated ABI 与网络协议是独立版本轴：3.0 使用 **Protocol v2 / minor 5**，兼容下限为 5。旧 minor 在握手阶段拒绝，不把旧 ContractId 当作 3.0 的 Session BindingId。握手仍校验 required capabilities、compression profile 与 frame/window 限制；契约绑定按精确 `RpcAssemblyHash` 校验。不支持的 wire generation 或不匹配的契约不得被当作可执行业务的输入。

发布要求验证当前 3.0 包的 Client/Server 互操作及拒绝路径的正确性。历史命名的 `eng/verify-protocol-v2-cross-version.sh` 实际从同一批当前包构建 Client/Server，覆盖双进程 Unary、Client/Server/Duplex Streaming 和 OneWay；它不是 2.0.3 ↔ 3.0 矩阵，不提供跨 major 成功互操作证据。该说明定义验证范围，不宣称任一候选已经通过。

### 迁移拦截器

已有的 `AddInterceptor` 仍在外层执行。需要读写强类型业务值时，Client 和 Server 的 Builder 使用相同的接口，按用途选择：

| 目的 | 接口与注册入口 | 调用约定 |
| --- | --- | --- |
| 改写请求 | `ISharpLinkRequestInterceptor` → `AddRequestInterceptor` | 同步返回原值或同类型替换值，框架继续调用。 |
| 改写成功响应 | `ISharpLinkResponseInterceptor` → `AddResponseInterceptor` | 同步返回结果，不接收异常、取消或 ACK、OneWay 完成信号。 |
| 等待下游或短路 | `ISharpLinkInterceptor` → `AddTypedInterceptor` | 这三类中只有它接收 `next`。实现者最多调用一次，直接返回或等待其结果，不得留到调用结束后使用。 |

全局注册不必逐方法改契约。单个非流业务参数保留原类型；多个非流业务参数由声明契约的程序集生成两端共用的只读结构体。
例如 `AddAsync(int x, int y, CancellationToken ct)` 的请求包含 `X`、`Y`，不包含取消令牌。
需要让多个方法共用一种请求类型时，在这些方法上显式标注 `[RpcRequest(typeof(Operands))]`，生成器会校验映射。
只匹配某种请求或响应类型时，用 `AddTypedInterceptorRegistration`；4.1 运行时通过 `ISharpLinkTypedInterceptorRegistryProvider.TypedInterceptors` 增删、启停或调整顺序，已受理的调用保留原快照。

生成式 Unary、ACK、OneWay 和三种流式 RPC 都可拦截。流的整次调用与逐条消息分开：
要转换流元素，分别注册 `RequestMessages` 或 `ResponseMessages`。OneWay 的本地完成不表示远端已执行。
用同一版 3.0 SDK 重新生成契约、代理和服务端 Stub，不能只替换运行时包。参见[完整注册与请求类型示例](observability.md#全局强类型拦截器)。

### 自定义客户端与测试替身：把业务契约注入应用

2.x 的测试客户端可以用 `Get<T>()` 直接返回业务替身。3.0 的 `ISharpLinkClient` 和 `ISharpLinkMultiClusterClient` 默认在 `CreateProxy<T>()` 抛出 `NotSupportedException`。`RpcProxy<T>` 没有公开构造器，本地契约句柄也由框架签发；不能把已有的 `T` 包装成已准备的代理。

业务代码改为接收契约接口（例如 `IOrders`）或应用自己的门面。生产启动时调用 `var proxy = client.CreateProxy<IOrders>();`，连接就绪后执行 `await proxy.PrepareAsync(timeout, cancellationToken);`，再注入 `proxy.Service`；单元测试直接注入实现 `IOrders` 的替身。

如果保留客户端包装器，它可以把 `CreateProxy<T>(options)` 原样转发给内层框架客户端并返回该代理，调用方仍须准备它。版本清单与换代协调是另一条边界：`GetLocalVersionInventory()`、`JoinVersionChangeAsync(...)` 等扩展方法要求接收者是内建客户端。需要这些能力时，由应用门面显式在真实内层客户端上调用。

### 生成式 Codec：空集合身份

托管元素的空数组、`Memory<T>` 和 `ReadOnlyMemory<T>` 解码结果可能复用同一空数组。因此，重复解码不保证得到不同的数组引用，空 Memory 之间的 `Equals` 也可能从不等变为相等。不要把空结果作为并发锁、请求身份或唯一字典键；区分调用时应使用显式标识。

空值和保留的 null/default 标记仍可区分；编解码字节、非空结果独占存储和输入校验不变。见[生成式空集合解码](generated-empty-collections.md)。

### 需要服务端调用上下文的方法要声明参数

3.0 移除 `SharpLinkCallContext.Current` 及其 `AsyncLocal`。没有上下文需求的方法无需改签名。依赖旧入口的代码按下列方式改造：

1. 在契约和实现末尾追加 `SharpLinkCallContextValue call = default`。调用端省略它；服务端显式传值给 helper。需要对象时保留 `SharpLinkCallContextSnapshot? context = null`，用框架注入的 `context.Call` 取值。不要在单例字段里保存本次调用。
2. 鉴权改为 `SharpLinkAuthorization.RequireScope(in call, "orders.read")` 等。四个辅助方法都以调用值为首参。旧拦截器和泛型拦截器均可从其参数的 `.Call` 获取。
3. 原来依赖父期限的下游调用必须显式传 `call.ParentDeadline`。在下游契约上按需增加可选 `SharpLinkParentDeadline parent = default`，放在取消令牌之后、服务端注入参数之前。缺省时不继承。见[显式调用上下文与子调用](calls-and-streaming.md#显式调用上下文与子调用)。
4. 用同一套 3.0 SDK 重新生成契约、服务和插件。手写通道和生成桥接实现同步更新[调用签名](rpc-channel-3.0-migration.md)。控制参数不进入载荷、方法 ID 或 wire hash，不改变协议版本。

## 手写 Generated Method Descriptor

普通业务契约无需改声明，但须重新生成契约、服务和插件。2.0.3 的正式生成产物是 API 4；
3.0 在实例化 Manifest 前校验 API 版本和精确 identity。未发布的开发产物不是兼容基线，
即使版本号相同也不要混用。清理旧构建和生成物，重新生成并整体部署，不要只替换 Runtime DLL。

手写 Manifest 或测试夹具现在通过五参数构造：

```csharp
var descriptor = new SharpLinkGeneratedMethodDescriptor(
    name, requestSchema, responseSchema, fingerprint, invocation);
var updated = descriptor with { Invocation = descriptor.Invocation with { MethodId = newId } };
var (methodName, request, response, methodFingerprint, facts) = updated;
```

`invocation` 必须提供完整且准确的 `RpcMethodDescriptor`；其契约 ID 要匹配外层契约，
服务端 Stub 如声明同一方法，也要准备出完全相同的描述符。`MethodId`、`Kind`、`SupportsCancellation` 仍可读取，
不能再单独 `init`。修改这些值时在 `Invocation` 中更新；不要从旧七参数填造缺失的调用事实。

## 历史参考：1.1.1 → 2.0

以下 2.0/API 4 说明保留历史迁移背景，不是 3.0 的当前 Generated ABI 或跨 major 兼容承诺；直接升级到 3.0 时以本页开头和 [3.0 Codec 迁移](unsafe-blit-3.0-migration.md) 为准。

SharpLink 2.0 将进程内 Generated ABI 从已发布的 1.1.1/API 3 原子升级一次到 API 4，同时把 Protocol v2 minor 升到 4，并以剩余 `TimeBudget` 取代跨机器绝对 deadline。2.0 的版本计算只以已发布的 1.1.1 为基线；开发期间出现过的中间 ABI 编号不构成兼容边界，也不会继续累加版本号。由于 `IRpcChannel` 调用 ABI 在 #287 中发生破坏性变化，所有 1.1.1/API 3 生成程序集都必须使用 2.0 SDK 重新生成。升级前让同一进程中的全部 SharpLink 包使用 2.0，并在独立环境完成 Client/Server 互操作、AOT、负载和故障测试。

## 同进程匿名管道

同进程客户端改用 `builder.UseTransport(offer.CreateLocalClientTransportFactory())`，不要继续调用
`UseAnonymousPipe(offer.InHandle, offer.OutHandle)`。local factory 只接受 listener 分配且尚未消费的
一次性 offer，复制 offer 不产生新连接许可。双方共用安全句柄对象，任一连接先释放都不会重复关闭
底层句柄。创建 local factory 后可以立即 Dispose offer；连接拥有句柄清理责任。
跨进程仍将继承的句柄字符串传给子进程，并由父进程在继承完成后调用 `CompleteHandleTransfer`。

## Generated ABI（API 4）与重新生成

2.0 Generator 只生成 API 4，2.0 Runtime 只接受 `Generated API = 4`、`Protocol = 2`，并要求 locator 携带当前 `SharpLinkGeneratedManifestVersions.AbiIdentity`。已发布的 1.1.1 生成程序集是 API 3，升级到 2.0 时会在 materialize Manifest 或发布任何运行时资源前明确拒绝 API 3，并要求重新生成。开发分支曾使用过的中间 ABI 编号不属于受支持输入，也不作为发布兼容性资产；如果旧开发 artifact 曾复用整数 API 4，但它没有当前 ABI identity，同样会在 materialize 前拒绝，避免同一整数误识别两种不兼容 binary shape。版本与 identity 校验只发生在 assembly load / registration / startup 边界，不进入任何调用热路径。

升级必须同时完成：

1. 把 SDK、Abstractions、Runtime、Client、Server、Hosting 和 serializer adapter 统一为 2.0。
2. 删除所有契约、服务和插件项目的旧 `bin`、`obj` 与缓存生成源码。
3. 重新构建全部 contract assemblies 和 service assemblies。
4. 重新构建并重新部署全部 plugin assemblies；不要把 1.1.x/API 3 与 2.0/API 4 生成程序集装入同一进程。

旧 artifact 在注册/启动期收到稳定的 version mismatch，例如：

```text
IncompatibleManifest: Manifest compatibility mismatch: API 3/4, Protocol 2/2,
Generator '2.0.0'. Action: delete stale generated outputs, then regenerate and
rebuild this assembly with the SharpLink SDK version that matches the current
Runtime.
```

`Assembly`、`LoadContext`（dynamic）、`Expected/Actual Generated ABI`、`Expected/Actual Protocol`、
`Expected/Actual ABI identity` 与 `GeneratorVersion` 字段在所有入口一致。修复方式始终是重新生成：删除旧输出，用当前
2.0 SDK 重新构建，而不是回退包版本或寻找兼容开关。

自动生成代码的用户不需要手写 Bridge。手写生成基础设施的高级用户需要同步采用 API 4：程序集 locator 使用包含 Manifest 类型、`apiVersion: 4`、`protocolVersion: 2`、Generator version 和 `SharpLinkGeneratedManifestVersions.AbiIdentity` 的自描述构造函数；`IRpcStub` 接收 `IRpcGeneratedServerBridge`，响应写入 `IBufferWriter<byte>`；`SharpLinkGeneratedContractDescriptor.StubFactory` 接收 `IRpcCodecProvider`；生成的 DTO Codec 实现 `IRpcCodec<T>` 与 `IRpcSizedCodec<T>`；自定义 Codec 绑定使用 `RpcCodecAttribute`/`RpcCodecImplementationAttribute` 并带 schema identity。

Generated ABI 与网络 minor 是独立版本轴。SharpLink 2.0 以 Protocol v2 minor 4 作为 TimeBudget wire baseline，不再提供 absolute-deadline fallback。该重构只进入 2.0，因此发布门禁只验证 2.0 Client/Server 互操作；pre-2.0 跨版本互操作不属于 2.0 的兼容性承诺。低于 minor 4 的握手会被拒绝，避免旧 absolute-deadline 字节被误解释为 TimeBudget。

## `SharpLinkCallOptions` 迁移

2.0 不保留 `SharpLinkCallOptions` 或兼容 options bag。旧调用点按能力迁移：

- `SharpLinkCallOptions.Metadata` → `client.GetWithMetadata<TContract>(metadata)`，用于调用方为单次/一组显式 invocation 选择 metadata；横切 metadata policy 仍可使用 Client interceptor。
- `SharpLinkCallOptions.Timeout` → 契约方法 `[Timeout]`，或普通 Unary 调用的 Client `UseRequestTimeout` / `DisableRequestTimeout` fallback policy。OneWay 和三类 Streaming 不自动继承 Client-wide fallback；它们可以从方法 `[Timeout]`、显式传入的父期限或 4.1 的 Peer 重入调用继承规则获得 `TimeBudget`。timeout 不再是业务方法伪参数。
- `SharpLinkCallOptions.Deadline` → 删除。2.0 不再公开或重建跨机器 absolute UTC deadline，也没有新的 per-call absolute-deadline 替代项；使用相对 timeout policy，并由 runtime 解析本地 monotonic `RpcDeadline`、在 wire 上只传播剩余 `TimeBudget`。
- 调用方取消仍使用业务方法原有的 `CancellationToken` 参数；它从来不是 `SharpLinkCallOptions` 字段。删除旧 options 伪参数时保留正常的 cancellation-token 参数；没有 token 的 RPC 必须明确审计 `[NonCancellable]`。
- `WaitForReady` 不再有每调用兼容开关；连接/readiness 使用 Client readiness API 和拓扑策略表达。

因此生成的业务签名和 `IRpcChannel` ABI 都不再接收 `SharpLinkCallOptions`。迁移时应删除旧 options 参数并重新生成全部 API 4 proxy/stub，而不是创建新的通用调用控制对象。

## Client request-timeout policy

2.0 不再为 Client builder 隐式选择 30 秒 request timeout。升级后，每个 `SharpClientBuilder` 和 `SharpLinkMultiClusterClientBuilder` 都必须在 `Build()` 前显式选择 request-timeout policy；旧代码如果没有选择，会在 Build 或 Generic Host 启动时抛出配置错误，而不是继续静默使用 30 秒默认值。

按应用意图选择以下一种：

```csharp
// 推荐策略：普通 Unary 使用 30 秒 Client fallback。
builder.UseRequestTimeout();

// 自定义普通 Unary fallback。
builder.UseRequestTimeout(TimeSpan.FromSeconds(10));

// 明确不提供 Client-wide fallback。
builder.DisableRequestTimeout();
```

方法 `[Timeout]` 仍优先于 Client fallback；显式传入的父期限仍是超时上限。OneWay 和三类 Streaming 不会仅因为选择了 Client-wide fallback 就自动获得该 fallback，它们可以使用方法 `[Timeout]` 或父期限。4.1 中，Peer 重入调用默认继承剩余时间。

MultiCluster coordinator 同样必须显式选择 policy。静态 child slot 以及运行时 Add/Replace child 在没有自行选择 timeout policy 时继承 coordinator 在 Build 后冻结的 policy；child 显式调用 `UseRequestTimeout(...)` 或 `DisableRequestTimeout()` 时覆盖 coordinator policy。迁移时应在 coordinator builder 上做一次明确选择，只在确有不同 lifetime 需求的 child 上覆盖。

## Multi-cluster runtime mutation result

运行时 slot mutation 的 public return contract 已收敛为 operation-specific structured result：

```text
AddClusterAsync     -> ValueTask<SharpLinkClusterAddResult>
ReplaceClusterAsync -> ValueTask<SharpLinkClusterReplacementResult>
RemoveClusterAsync  -> ValueTask<SharpLinkClusterRemovalResult>
```

旧代码若只是 `await client.AddClusterAsync(...);` / `await client.ReplaceClusterAsync(...);` 并忽略返回值，可以继续按语句形式调用；需要处理正常 control-plane rejection 的代码应改为检查 `Succeeded` 与 `FailureCode`，不要再依赖 `InvalidOperationException` / `ArgumentException` message。稳定分支包括 `AlreadyExists`、`NotFound`、`Busy`、`LifecycleClosed`、`RouteConflict`、`CapacityExceeded`、replacement 的 `CandidateUnavailable`，以及外部实现未 opt-in 时的 `UnsupportedByImplementation`。诊断 `Message` 不是机器分支 contract。

Add 的 `Succeeded = true` 只表示本地 slot/routes publication 已提交，不代表远端 Ready；需要立即发起 RPC 时继续显式 `WaitForReadyAsync(cluster)`。Replace 保持 ready-before-swap：`Published = false` 的 expected failure 保留旧 generation；swap 已提交时 `Succeeded = true` / `Published = true`，旧资源的 bounded retirement 另由 `ReferencesReleased` / `ForcedStop` 报告。Remove 保留相同 cleanup 字段，并把 valid-but-missing / Busy / lifecycle closed 收敛为 structured rejection。

自定义多集群运行时可用 `ISharpLinkMultiClusterMutationControl` 支持整组 slot mutation。
扩展先校验参数和预取消；不支持时不运行任何 configure，不接管候选。外部 provider 只在操作中借用
已配置 builder，若构建 child，则负责其发布前的处置；发布后由协调器负责，调用方取消不撤销发布。

明显非法参数、configure/builder/manifest 错误、caller cancellation、内部 invariant、unexpected cleanup/runtime failure 仍然抛异常。不要用 catch-all 把这些异常转成普通 result；也不要引入旧 throwing overload 或 generic `Result<T>` compatibility shim。

## Runtime engine API boundary

`IRpcSession`、`IStreamManager`、raw stream dispatcher interfaces、`PooledAsyncStreamDispatcher<T>`、
`RpcSession`、`StreamManager` 和 `RpcSessionExtensions` 不再是公开扩展面。不要构造或控制 Session、读取其 PipeReader、注册 raw
dispatcher、设置 peer activity，或直接发送 protocol control frame。自定义传输应实现
`ITransportConnection` 并经 `IClientTransportFactory` 或 `IServerTransportListener` 配置到 Builder；
generated server code 继续使用 API 4 的 `IRpcGeneratedServerBridge`。完整的 public API diff、保留 SPI
和 ownership 说明见 [`runtime-phase-16-engine-api.md`](runtime-phase-16-engine-api.md)。

## Builder 构建计划与单次使用

`SharpClientBuilder` 和 `SharpLinkServerBuilder` 现在在 `Build()` 中先冻结完整
BuildPlan，再 materialize framework-owned 资源并提交所有权。Builder 本身是一次性的：无论
Build 成功或失败，后续的 `Build()` 或 `Use*`/`Add*` 调用都会抛出
`InvalidOperationException("This SharpLink builder has already been consumed.")`。需要另一个
Client 或 Server 时，创建新 Builder，不要修改或复用已经 Build 过的实例。

Client topology 也必须在第一次配置时确定。`UseTransport`、`UseEndpoints` 和
`UseEndpointResolver` 不能混用，也不能重复配置同一种 topology；第二次调用会立即失败。静态
endpoint 与 manifest source 只在 Compile 时取一次快照，随后修改原 collection、attribute 字典或
options 不会影响已经编译的 plan。多集群会用同一个 child plan 同时执行预算检查和 materialize，
不再存在 endpoint 预检缓存。

详见 [`runtime-phase-11-build-plan.md`](runtime-phase-11-build-plan.md)。

## Server handshake admission 默认值

Server 的 connection admission 仍然使用现有的 `MaxConcurrentConnections` / `MaxConcurrentHandshakes` 两层边界，但 `MaxConcurrentHandshakes` 的默认行为发生了安全收紧：默认 live connection 上限仍为 1024；默认独立 handshake 上限现在为 64。handshake slot 覆盖 TLS、Protocol v2 与应用认证，并在连接进入 Ready 时立即释放。

如果应用只把 `MaxConcurrentConnections` 配到 64 以下而没有显式设置 handshake 上限，默认 handshake 上限会自动取更低的 connection bound。显式正值仍不能高于 connection bound。

旧版 `MaxConcurrentHandshakes = 0` 的含义保留为显式 opt-out；需要恢复“没有独立 handshake 上限、只由 connection bound 限制”的旧行为时可写：

```csharp
serverBuilder.UseConnectionAdmission(options =>
{
    options.MaxConcurrentConnections = 1024;
    options.MaxConcurrentHandshakes = 0;
});
```

默认值变化不会修改 Protocol v2、TLS wire bytes、认证协议或成功连接生命周期。因为 over-limit handshake 仍采用现有的立即关闭语义，滚动发布或大规模同时重连超过默认安全边界时应错峰/重试；确有容量数据支持时，也可以显式提高正值，但不得高于 `MaxConcurrentConnections`。启动日志会输出最终生效的 `max_connections` / `max_handshakes`。

## Client readiness API

端点拓扑就绪是可选能力 `ISharpLinkClientTopologyReadiness`，不是 `ISharpLinkClient` 的必需成员。内置固定、静态多端点与 resolver Client 提供该能力。在 `ISharpLinkClient` 上使用 `GetReadinessSnapshot()` 或 `WaitForReadinessAsync(minimumReadyEndpoints, token)` 时，扩展方法会转发给真实 provider；不支持时报告 `NotSupportedException`，不会伪造端点统计。第三方实现需要针对 3.0 重新编译；若实现或包装支持该能力，应显式提供或转发。拓扑阈值等待在需要时会加入共享连接操作，`ConnectAsync` 本身不承诺等待多个端点收敛。只想等待已启动 Client 的调用就绪时，用 `WaitForReadyAsync()`；取消只影响该调用方的等待。

## 包依赖变化

`SharpLink.Sdk` 2.0 只依赖 `SharpLink.Abstractions` 并携带 Analyzer/Source Generator，不再传递引入 `SharpLink.Runtime`。纯契约项目继续只引用 SDK；Client、Server 或 Hosting 应用引用相应应用包，由应用包引入 Runtime。直接使用 Runtime API 的库必须显式引用 `SharpLink.Runtime`。

官方 SharpPack adapter 的公开类型从 `SharpLink.Runtime` 命名空间移动到 `SharpLink.Serializer.SharpPack`。例如：

```csharp
[assembly: RpcCodecAdapter(
    typeof(ThirdPartyGraph),
    typeof(SharpLink.Serializer.SharpPack.SharpPackRpcCodecAdapter))]
```

## 1.1.1 公共 API 迁移对照

以实际 NuGet 1.1.1 包为基线的完整 public/protected 差异保存在
[`eng/public-api/1.1.1-to-2.0.0.diff`](../eng/public-api/1.1.1-to-2.0.0.diff)。
SDK 中的 type forwards 也参与审计。下表补充上述专题，覆盖签名删除、替换与默认值变化；
新增 capability 的精确成员以 [`2.0.0 API 基线`](../eng/public-api/2.0.0) 为准。

| 1.1.1 入口或行为 | 2.0 迁移 |
| --- | --- |
| `CompileSymbols.Debug` | 使用 C# 自带的 `[Conditional("DEBUG")]`；构建符号常量不再作为 RPC 公共 API。 |
| `IRpcChannel.Invoke*` options、`SendClientStreamAsync` | 重新生成 API 4；metadata 进入窄参数，client stream 通过 `IRpcClientStreamSink`。业务代码只调用契约 proxy。 |
| `IRpcStub.Invoke*` 的 Session/专用 writer 参数 | 改为 `IRpcGeneratedServerBridge` 和 `IBufferWriter<byte>`，由 Generator 生成。 |
| `IRpcGeneratedCodecFactory.SchemaId/WireFormatId`、adapter `WireFormatId`、registration attribute 的第三参数 | 采用 `CodecHash` 与 `[RpcCodecSemanticIdentity]`；改变 wire 含义时改变 semantic identity。详见 [契约与 Codec](contracts-and-codecs.md)。 |
| Client/Server `UseCodec<T>`、Client `UseSerializer` | Generated RPC 在契约中用 `[RpcCodec]`/`[RpcCodecImplementation]` 或 adapter attribute 绑定；不能用运行时 resolver 覆盖冻结的 generated Codec。Standalone Context 的 `AddCodec`/resolver 仍供独立 codec 使用（2.0 的历史行为；3.0 已退役，见 [3.0 UnsafeBlit/Codec 迁移](unsafe-blit-3.0-migration.md)）。 |
| `SharpLinkGeneratedAssemblyManifestAttribute(Type)` | 重新生成携带 API、Protocol、Generator version 和 ABI identity 的 locator。 |
| `SharpLinkGeneratedContractDescriptor` 旧构造函数和 factories | 重新生成 provider-aware proxy/stub factory；无 legacy 构造函数或 adapter。 |
| `ISharpLinkClient` / `ISharpLinkServer` 直接声明的 assembly registry 方法 | 4.1 的内建端点提供 `SharpLink.Abstractions.Capabilities.ISharpLinkAssemblyRegistry`。使用前先检查此能力。 |
| Server `RunAsync` | `await StartAsync()` 后由应用等待 `WaitForShutdownAsync()`；关闭时等待 `StopAsync()`，最终 `DisposeAsync()`。Generic Host 使用 Hosting 集成。 |
| `SharpLinkCallContextSnapshot.Deadline`、Server invocation `Deadline`、Client invocation `Options` | 删除 absolute UTC deadline；使用 cancellation、metadata 与相对 timeout policy，详见本页调用选项章节。 |
| `ProtocolV2FrameFlags.HasDeadline` | `HasTimeBudget`；禁止把旧 deadline 字节当作新字段。双方整体升级至 minor 4。 |
| `ProtocolV2Error` / `ProtocolV2HandshakeRequest` 构造签名 | 使用新结构的 error detail / handshake 字段，勿手工拼旧 wire frame；参见 [协议](protocol-v2.md) 与 [错误详情](error-details.md)。 |
| `SharpLinkHealthCheckResult.Status` 可写非空状态 | 先检查 `Outcome`；仅 `Success` 含远端 `Status`。NotReady/Unavailable/Unsupported 不伪造远端状态，禁止写 `Status` init 属性。 |
| MultiCluster Add/Replace 无返回值的 extension、Remove 旧结果 | 检查 operation-specific result；忽略返回值的 await 语句仍可编译，方法组/委托须更新返回类型。 |
| `SharpLinkCircuitBreakerOptions` / `SharpLinkRetryOptions` | 保留具体配置类，并实现对应 Abstractions 接口；runtime update 使用 capability/result API，不操作内部 engine。 |
| `NamedPipes()` / `UseNamedPipe(name)`、factory/listener 构造函数默认值 | 重新编译可选参数调用；默认启用 `CurrentUserOnly`。需要自定义策略时传 `NamedPipeTransportOptions`，参见 [传输](transports.md)。 |
| Server `UseTcp(port, ip = "0.0.0.0", ...)` | port-only 现在只监听 loopback；对外监听用 `UseTcp(port, address)`。非 loopback 必须配置 TLS 和 required authentication，或分别显式选择 `AllowUnencrypted()` / `AllowUnauthenticated()`；见 [安全配置](security.md)。TLS overload 同样显式选择监听范围。 |
| `ISharpLinkCompressionProvider.Compress` / `Decompress` 返回 `SharpLinkCompressionResult` | 实现 `TryCompress -> bool` 和 `Decompress -> void`，完整消费输入并遵守有界 writer；false 表示候选压缩不适用。 |
| `SharpLinkCompressionOptions.MinimumPayloadBytes/MinimumSavingsBytes/MinimumSavingsRatio` | 删除手动阈值，使用 Runtime 自适应压缩策略；注册 provider 即可。 |
| 内置 Brotli factory、`SharpLinkCompressionResult`、旧压缩 profile | 引用独立 `SharpLink.Compression.Zstd` 或实现 provider。不得复用不兼容的旧 profile identity。 |
| SharpPack adapter 的 Runtime namespace、`WireFormatIdentity` | 移至 `SharpLink.Serializer.SharpPack`，以 semantic identity / CodecHash 管理兼容性。 |
| public Session/StreamManager/raw dispatcher 及全部构造与 mutator | 删除直接 engine 调用；传输扩展实现 factory/listener/connection，流操作使用契约 `IAsyncEnumerable<T>`。 |

## Runtime 配置更新与 Session 刷新

从正式发布的 2.0.3 迁移运行时写入时，使用下表中的结构化入口并检查 `Succeeded` 与
`FailureCode`，不要靠异常或 `Message` 判断正常拒绝。非法参数、配置、调用方取消、
provider 故障与非预期内部错误仍抛异常。其中 reconnect、request timeout、heartbeat、retry、endpoint admission、circuit breaker 及两端旧 interceptor 链替换的根接口写入改用 Try。根读取、两个本地压缩旧写及两个异步写保留；应用启动时的 Builder 设置不改名。

| 2.0.3 运行时入口 | 3.0 结构化替代 |
| --- | --- |
| Client `UpdateReconnectPolicy(policy)` | `TryUpdateReconnectPolicy(policy)` |
| Client `UpdateHeartbeat(interval, timeout)` | `TryUpdateHeartbeat(interval, timeout)` |
| Client `UpdateHeartbeatInterval(interval)` / `UpdateHeartbeatTimeout(timeout)` | `TryUpdateHeartbeatInterval(interval)` / `TryUpdateHeartbeatTimeout(timeout)`；勿用先读再写两字段模拟单字段。 |
| Client `UpdateRequestTimeout(timeout)` / `DisableRequestTimeout()` | `TryUpdateRequestTimeout(timeout)` / `TryDisableRequestTimeout()` |
| Client `UpdateRetryPolicy(options)` / `UpdateRetryPolicy(policy)` / `UpdateRetryPolicy(policy, limits)` / `DisableRetry()` | 对应的三个 `TryUpdateRetryPolicy(...)` 重载或 `TryDisableRetry()`。 |
| Client `UpdateEndpointAdmissionPolicy(policy)` / `DisableEndpointAdmissionPolicy()` | `TryUpdateEndpointAdmissionPolicy(policy)` / `TryDisableEndpointAdmissionPolicy()` |
| Client `UpdateCircuitBreaker(options)` / `DisableCircuitBreaker()` | `TryUpdateCircuitBreaker(options)` / `TryDisableCircuitBreaker()` |
| Client `UpdateRequestCompressionPolicy(policy)` | `TryUpdateRequestCompressionPolicy(policy)`；改本机请求发送策略。 |
| Client `SetResponseCompressionPreferenceAsync(allow, token)` | `await TrySetResponseCompressionPreferenceAsync(allow, token)`；改对端回包偏好，取消只结束当前等待。 |
| Client / Server `ReplaceInterceptors(interceptors)` | 各自 `TryReplaceInterceptors(interceptors)`；替换旧拦截链，不改 typed 注册表。 |
| Server `PublishDesiredSessionAsync(configuration, mode, token)` | `await TryPublishDesiredSessionAsync(configuration, mode, token)`；用专用 result，发布与实际 rollout 分开。 |
| Server `UpdateResponseCompressionPolicy(policy)` | `TryUpdateResponseCompressionPolicy(policy)` |
| Client / Server `UpdateRpcSessionFlushPolicy(size, latency)` / `UpdateTelemetryDetailPolicy(mode)` | 各端的 `TryUpdateRpcSessionFlushPolicy(size, latency)` / `TryUpdateTelemetryDetailPolicy(mode)` |
| Server `UpdateCallCapacity(perConnection, perServer)` / `UpdateConnectionAdmission(configure)` | `TryUpdateCallCapacity(perConnection, perServer)` / `TryUpdateConnectionAdmission(configure)`；分别控制活跃调用和连接/握手。 |
| Server `EnableAdmissionControl(configure)` / `UpdateAdmissionControl(configure)` / `DisableAdmissionControl()` | `TryEnableAdmissionControl(configure)` / `TryUpdateAdmissionControl(configure)` / `TryDisableAdmissionControl()` |
| Client `UpdateFixedConnectionPoolSizing(...)` / `UpdateClusterConnectionPoolSizing(...)` | `TryUpdateFixedConnectionPoolSizing(...)` / `TryUpdateClusterConnectionPoolSizing(...)` |
| Client `UpdateLoadBalancing(...)` / `UpdateEndpointSelector(...)` | `TryUpdateLoadBalancing(...)` / `TryUpdateEndpointSelector(...)`；可用 `TryGetEndpointSelectionPolicySnapshot` 探测并读取。 |

需要读取旧 Client 的 `GetReconnectPolicy`、`GetHeartbeatConfigurationSnapshot`、
`GetRequestTimeoutPolicySnapshot`、`GetRetryPolicySnapshot`、`GetEndpointAdmissionPolicySnapshot`
或 `GetCircuitBreakerPolicySnapshot`，可分别检测 `ISharpLinkClientReconnectControl`、
`ISharpLinkClientHeartbeatControl`、`ISharpLinkClientRequestTimeoutControl`、`ISharpLinkClientRetryControl`、
`ISharpLinkClientEndpointAdmissionControl`、`ISharpLinkClientCircuitBreakerControl` 后调用同名读取。
Server 的 `DesiredSession` 在 `ISharpLinkServerDesiredSessionControl` 上可读。

```csharp
// 引用 SharpLink.Client；client 可是内建或显式支持心跳控制的外部实现。
var update = client.TryUpdateHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12));
if (!update.Succeeded)
    Console.WriteLine(update.FailureCode);
```

未提供可选能力时，写入返回 `UnsupportedByImplementation`，不试探旧 throwing 成员。
在 4.1 中，用 `client is ISharpLinkTypedInterceptorRegistryProvider { TypedInterceptors: var registry }` 查找已有注册表，
装饰器可转发而不构造新 registry。版本库存和版本协调不同：两端的
`VersionInventoryExtensions` / `VersionCoordinationExtensions` 要求真实内建端点。
本地库存、连接与 peer 列表只读取本地状态；远端库存查询绑定确切物理会话，跨端协商还需
对应参与 token 与 wire 交互。包装器应该使用真实内层端点，而不是伪造 token 或推断会话。

连接的 desired session 配置与实际协商分别报告；发布成功不等于已有 Session 已应用。
主动换代使用 [session-refresh](session-refresh.md) 的有界流程，检查 Ready/retirement。
完整结果语义见 [control-plane-results](control-plane-results.md)。

## RuntimeContext、Catalog 与释放所有权

普通应用通过 Client/Server Builder 配置 Runtime、时间和协议策略。独立 codec 工具仍可用
`SharpLinkRuntimeContextBuilder.Build()` 创建实例，并由创建者 `Dispose()`；没有 process-default
Context，也不能把 Context 在构造后绑定到 Session。Context 拥有其 buffer pool、generated codec
registration 和 adapter scopes；传入的 `TimeProvider` 仍属调用方，框架不释放它。
Client/Server 持有的 Context 随 owner 关闭释放，不由业务代码提前释放。

`SharpLinkGeneratedAssemblyCatalog` 是 generated bootstrap 基础设施（隐藏于 IntelliSense），
不是应用动态注册入口。动态模块通过 client/server 提供的 `SharpLink.Abstractions.Capabilities.ISharpLinkAssemblyRegistry` 管理；等待返回的
references-released 结果之后，应用才释放自身 Assembly/Type/proxy 引用并请求卸载 ALC。
Catalog 保留弱引用不代表应用引用已经释放。详见 [边界 ADR](adr/0001-2.0-public-api-and-packages.md)。

## 从 0.7.x

- MemoryPack 扩展和 `RpcExternalCodec` 已删除。复杂图使用通用 Codec Adapter SPI；官方实现为 `SharpLink.Serializer.SharpPack`。
- 多 endpoint、Resolver、Retry、Circuit Breaker 和 multi-cluster 使用当前 Builder API；不要依赖旧实验接口或进程级默认 serializer state。
- 动态模块必须提供兼容 generated Manifest，并遵守注册、替换、排空、注销和 collectible ALC 所有权。

## 从早期 0.8.x

- 使用具体 `SharpLinkErrorCode`；`Unknown` 不能作为 wire error 或 `SharpLinkException` code。
- required/non-nullable response 与 stream item 不能由 custom Codec 返回 null；违反现在是 `DataLoss`。
- Codec 必须完整消费 payload，拒绝非规范 null、整数、UTF-8 和尾随字节。
- Client/Server interceptor 的 `next` 只能调用一次并必须被等待；响应调用不能静默不调用 `next`。
- `[NonCancellable]` 明确表示服务业务不接收 token；调用方取消不保证业务停止。
- Shutdown、resolver、hosted service、transport 与动态模块 cleanup 的异常会被保留和观察，不再静默吞掉 sibling failure。

## 文档与包

- 发布源码所有公开 API 由 CS1591 gate 强制 XML 注释。
- 每个运行时 NuGet 包包含与主程序集同名的 XML IntelliSense 文件。
- 旧 `audit-*`、`migration-0.x.*`、`performance-0.x.*` 是开发过程证据，不是 2.0 用户契约，已由当前主题文档、CHANGELOG、测试和最终性能基线替代。

## 当前 3.0 升级清单

1. 统一 SDK（含 Generator）、Abstractions、Runtime、Client、Server、Hosting 和 serializer adapter 为匹配的 3.0；同一进程不混装旧 major。
2. 清理所有契约、服务和插件项目的旧 `bin/obj`，重新生成 API 5，并核对当前 owner-bound ABI identity；把 Generator diagnostics 当错误处理。
3. 为每个 Client 和 MultiCluster builder 显式选择 `UseRequestTimeout()`、`UseRequestTimeout(timeout)` 或 `DisableRequestTimeout()`；不要依赖旧的隐式 30 秒 fallback。
4. 为所有没有 token 的 RPC 显式确认 `[NonCancellable]` 是否合理。
5. 验证 DTO field id、required/nullability 和 custom Codec wire identity。
6. 验证 TLS、authentication、authorization、metadata 与错误消息不泄露敏感数据。
7. 验证 Unary、OneWay、三类 Streaming、deadline、取消、断连和 Server Stop。
8. 若使用 topology/resilience，验证 generation churn、last-good、retry deadline 和 breaker。
9. 若使用动态模块，验证替换期间旧调用排空与 ALC 最终回收。
10. 对实际发布入口执行包含五种调用形态的 NativeAOT smoke（若适用）、PackageSmoke 和固定负载基线。

Protocol v2 的当前 wire 定义见 [protocol-v2.md](protocol-v2.md)。当前 Generated ABI（API 5）与 Protocol v2 minor 5 是独立版本轴；3.0 发布门禁验证当前包互操作与正确拒绝，不增加 2.0.3 跨 major 兼容承诺。
