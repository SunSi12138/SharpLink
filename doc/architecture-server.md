# Server 子系统架构

返回[架构总览](architecture.md)。`SharpLink.Server` 负责接入、服务注册、身份验证、准入、执行与排空。它依赖 Abstractions、[Runtime](architecture-runtime.md) 和 [Client](architecture-client.md)。监听端通过 Client 发起反向请求，拨号端通过 Server 提供的扩展承接反向服务。Generic Host 封装留在 Hosting。详见[项目引用边界](project-reference-boundaries.md)。

## 从监听到方法路由

1. `SharpLinkServerBuilder` 收集监听、服务、认证、准入与中间件配置。`Build` 校验服务所有权，建立实例级注册表和运行时上下文。生成的 Manifest、描述符、Stub 和 Activator 提供静态调用与构造入口。
2. 服务端启动监听器，为接入的物理连接建立协议状态。双方完成 [Protocol v3](protocol-v3.md) 协商和正向认证，服务端按契约声明逐项返回绑定结果。
3. 服务端按契约 ID 确定目标注册。指纹不同时，根据调用方声明的方法 ID 和签名哈希检查调用形态及 Codec 身份。候选服务可增加方法，但需满足调用方要求的全部方法。无法验证兼容性时拒绝整项绑定。
4. 每条成功绑定记录目标版本和方法路由。收到请求时，服务端校验当前会话内的路由槽位和代次，从同一注册取得方法描述、生成 Stub 和服务实例。已复用的槽位不能把旧请求交给新实现。

契约兼容检查不保证任意 DTO 布局变化可读。位置编码的变更要单独核对，详见[契约与 Codec](contracts-and-codecs.md)。

## 反向服务与会话发布

[Peer RPC](peer-rpc.md) 让两端同时接收调用。双方启用并协商 `PeerBidirectionalRpc` 后，正向会话上才会建立反向逻辑会话。只有一端启用时，仍可继续正向 RPC。

| 配置 | 拨号端 | 监听端 |
| --- | --- | --- |
| 服务暴露 | 通过 Server 包在 `SharpLink.Client` 命名空间提供的 `AddService<T>(instance)` 扩展显式注册回调 | 注册正向服务。`EnablePeerRpc()`、`UsePeerAuthenticator(...)` 或 `OnPeerConnected(...)` 可开启反向协商 |
| 正向认证 | `UseAuthenticator` 创建凭据 | `UseAuthenticator` 配置 `ISharpLinkServerAuthenticator`，可用 `RequireAuthentication()` 要求认证 |
| 反向认证 | `UsePeerAuthenticator` 验证监听端凭据 | `UsePeerAuthenticator` 提交凭据 |
| 反向调用 | `UsePeerAdmissionControl` 和 `AddPeerInterceptor` 控制反向入站处理 | 通过 `server.Peers` 找到 `IPeerSession`，用 `peer.GetProxy<T>()` 发起调用 |

监听端单独调用 `AddService` 不会开启 Peer。监听端使用 `AddService` 或启用 Peer 会关闭自动服务注册。已有服务应通过 `EnableService<T>()`、`ReplaceService<T>(...)` 或 `AddService<T>(...)` 明确暴露。应用负责管理传入的实例及其并发访问。

监听端完成反向握手后先登记会话，再调用 `OnPeerConnected`。此时拨号端的 `ConnectAsync` 可能早已返回。通知回调应尽快结束，未处理的异常会导致断连。未启用 Peer 时访问 `server.Peers` 会抛出 `NotSupportedException`。

- 回到当前请求的原连接时，用 `TryGetSessionById(call.SessionId, out var peer)`，先检查 `SessionId` 是否存在。
- 按设备身份发起新请求时，`TryGetSession(peerId, out var peer)` 在同一身份的活跃连接中轮询。`GetSessions(peerId)` 给出该身份的活跃连接。身份取自正向认证结果的 `Subject`，按大小写精确匹配。匿名会话只能按连接定位。
- 代理锁定该物理会话。断连后需重新获取会话和代理。重入调用默认[继承剩余时间](peer-rpc.md#让重入调用共享截止时间)，取消令牌需单独传递。反向调用独立认证，不自动继承正向身份和请求元数据。

## 准入与统一中间件

服务端根据当前准入策略决定执行、排队或拒绝。排队、分区计数和许可都随调用生命周期结算。客户端输入流可在等待期间有界保留原始数据。当中间件放行并进入生成调用入口时，Runtime 激活已有输入路由。取消或拒绝时要回收已接收的数据和信用。详见[接入控制](admission-control.md)。

两端使用 `AddInterceptor` 注册 `ISharpLinkInterceptor` 或 `SharpLinkInterceptorRegistration`。每次调用使用确定的中间件链。

| 行为 | 入口与约束 |
| --- | --- |
| 包围或短路 | `InvokeAsync<TRequest, TResponse>` 或 `Around` 系列。每个阶段最多调用一次 `next.InvokeAsync`，并等待或返回下游结果 |
| 变换请求和成功响应 | `OnRequest`、`OnResponse` 或对应的强类型注册。ACK 和 OneWay 都用 `SharpLinkNoResponse`，只有 ACK 等待远端确认 |
| 变换流元素 | `RequestMessages`、`ResponseMessages` 逐项处理。在流完成或释放时结束相关资源的使用 |
| 观察完成 | 调用下游前取得 `next.Observe()`，按结果形态观察响应或流尾 |

服务方法和中间件按需接收 `SharpLinkCallContextValue` 或快照，无需设置调用级 `AsyncLocal`。`Authentication` 来自接收端认证结果。请求元数据由调用方提供。业务可显式检查租户、权限和凭据有效期。标量或 ACK 用 `SetResponseHeaders`，输出流用 `SetResponseTrailers`。非空值只能写入一次，受 `MaxMetadataBytes` 限制。

服务端先确定取消或期限终止原因，再通知业务代码。`IRpcExceptionMapper` 将业务异常映射为可公开的错误，Runtime 编码和传输结果。详见[中间件](runtime-interceptors.md)、[安全](security.md)与[异常映射](server-exception-mapping.md)。

## 注册更新与只读发现

`StageCanaryAsync(primary, candidate)` 可在主代继续服务时发布候选代。服务端可在发布后用 `SetCanaryRouter(contractId, router)` 为未指定代次且两代均兼容的新绑定选择起始代次。已有绑定的目标保持不变。长连接上的逐请求切流和即时回滚由客户端控制，见[双代选路](generation-lifecycle.md#assigning-new-bindings-on-the-server)。确认相关连接都已切换后，再通过[可选注册接口](dynamic-modules-and-multicluster.md#动态程序集注册)的 `UnregisterAssemblyAsync` 让退出的程序集排空。普通 `ReplaceAssemblyAsync` 会直接开始排空原代。需要参与协调切换时使用 [`JoinVersionChangeAsync`](coordinated-version-change.md)。

生成器为 `[SharpLinkDiscoverable]` 契约生成静态 Schema。服务端还需注册服务、启用认证，通过 `EnableSchemaIntrospection` 配置授权与白名单。`Allow<TContract>()` 限定类型，`Allow(contractId)` 跟随该 ID 的当前注册代次。客户端通过 `ListSchemasAsync` 和 `GetSchemaAsync` 获取描述数据。方法调用权限另行校验。[JSON-RPC 网关](json-rpc.md)独立控制可发现的路由。

在线更新准入使用 `UpdateAdmissionControl`。调用方应检查返回结果的 `Succeeded` 与 `FailureCode`，再判断配置是否生效。详见[控制面结果](control-plane-results.md)。

## 排空与最终释放

| 操作 | 影响 |
| --- | --- |
| `peer.InitiateGoAwayAsync(...)` | 将会话移出活跃选择，停止接收新工作，等待反向在途调用与待发送数据，发送 GoAway。返回时正向调用可能仍在收尾 |
| `server.StopAsync(grace, ct)` | 停止接入，两个方向已接收的工作共用宽限期。超时后剩余请求可能被取消或失去响应。`ct` 取消本次等待，已开始的排空继续进行 |
| `peer.DisposeAsync()` | 断开物理连接，两个方向都受影响。拨号端可能重连 |

服务方法返回输出流时，服务实例、依赖注入作用域和注册代次仍可能被枚举器持有。框架和传输可以在有界停止流程中关闭。未协作终止的调用可能晚于 `StopAsync` 返回，最后一个持有者退出后才能清理相关资源。详见[服务托管](hosting-and-services.md)、[输出流生命周期](output-stream-physical-lifetime.md)和[代次管理](generation-lifecycle.md)。
