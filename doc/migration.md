# 迁移到 SharpLink 3.x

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

- **Builder 子类**：`SharpClientBuilder`、`SharpLinkServerBuilder` 已是 `sealed`。把子类中的配置改成接收 Builder 的方法或扩展方法；需要持有状态时，用组合代替继承。Server 的扩展接口 `ISharpLinkServerBuilder` 保留。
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
只匹配某种请求或响应类型时，用 `AddTypedInterceptorRegistration`；运行时通过 `TryGetTypedInterceptors` 增删、启停或调整顺序，已受理的调用保留原快照。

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
- `SharpLinkCallOptions.Timeout` → 契约方法 `[Timeout]`，或普通 Unary 调用的 Client `UseRequestTimeout` / `DisableRequestTimeout` fallback policy。OneWay 和三类 Streaming 不自动继承 Client-wide fallback；它们需要方法 `[Timeout]` 或显式传入父期限 才会携带对应 `TimeBudget`。timeout 不再是业务方法伪参数。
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

方法 `[Timeout]` 仍优先于 Client fallback；显式传入的父期限 仍是独立 hard cap。OneWay 和三类 Streaming 不会仅因为选择了 Client-wide fallback 就自动获得该 fallback，它们仍依赖方法 `[Timeout]` 或显式传入父期限。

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

Client topology 也必须在第一次配置时确定。`UseTransport`、`UseEndpoint`/`UseEndpoints` 和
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
| `ISharpLinkClient` / `ISharpLinkServer` 直接声明的 assembly registry 方法 | 统一继承 `ISharpLinkAssemblyRegistry`；普通调用语法不变，显式接口实现需要重编译并调整所属接口。 |
| Server `RunAsync` | `await StartAsync()` 后由应用等待 `WaitForShutdownAsync()`；关闭时等待 `StopAsync()`，最终 `DisposeAsync()`。Generic Host 使用 Hosting 集成。 |
| `SharpLinkCallContextSnapshot.Deadline`、Server invocation `Deadline`、Client invocation `Options` | 删除 absolute UTC deadline；使用 cancellation、metadata 与相对 timeout policy，详见本页调用选项章节。 |
| `ProtocolV2FrameFlags.HasDeadline` | `HasTimeBudget`；禁止把旧 deadline 字节当作新字段。双方整体升级至 minor 4。 |
| `ProtocolV2Error` / `ProtocolV2HandshakeRequest` 构造签名 | 使用新结构的 error detail / handshake 字段，勿手工拼旧 wire frame；参见 [协议](protocol-v2.md) 与 [错误详情](error-details.md)。 |
| `SharpLinkHealthCheckResult.Status` 可写非空状态 | 先检查 `Outcome`；仅 `Success` 含远端 `Status`。NotReady/Unavailable/Unsupported 不伪造远端状态，禁止写 `Status` init 属性。 |
| MultiCluster Add/Replace 无返回值的 extension、Remove 旧结果 | 检查 operation-specific result；忽略返回值的 await 语句仍可编译，方法组/委托须更新返回类型。 |
| `SharpLinkCircuitBreakerOptions` / `SharpLinkRetryOptions` | 保留具体配置类，并实现对应 Abstractions 接口；runtime update 使用 capability/result API，不操作内部 engine。 |
| `NamedPipes()` / `UseNamedPipe(name)`、factory/listener 构造函数默认值 | 重新编译可选参数调用；默认启用 `CurrentUserOnly`。需要自定义策略时传 `NamedPipeTransportOptions`，参见 [传输](transports.md)。 |
| Server `UseTcp(port, ip = "0.0.0.0", ...)` | port-only 现在只监听 loopback；对外监听显式传地址或使用 `ListenOn*`。非 loopback 必须配置 TLS 和 required authentication，或分别显式选择 `AllowUnencrypted()` / `AllowUnauthenticated()`；见 [安全配置](security.md)。TLS overload 同样显式选择监听范围。 |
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
3.0 的 typed 拦截器注册表用 `TryGetTypedInterceptors(out var registry)` 发现已有实例，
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
不是应用动态注册入口。动态模块用 client/server 的 `ISharpLinkAssemblyRegistry`；等待返回的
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
