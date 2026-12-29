# 安全

SharpLink 4.0 分别配置传输加密、连接认证和逐调用授权。跨主机部署时，请同时启用 TLS 和应用认证，并在服务处理业务前检查权限。只启用认证不会加密凭据。

## Client 凭据

`ISharpLinkClientAuthenticator.CreatePayloadAsync` 为本方向的每次 RPC 握手返回不透明字节。回调可获取短期凭据。并行建池、扩容和重连可能并发调用回调，返回的字节应在握手发送期间保持稳定。不要记录凭据，也不要把握手凭据放进调用 Metadata。

凭据提供者也不要把令牌、密钥或认证载荷写入异常消息、内部异常、异常数据或自己的日志。后台建连失败时，如果 SharpLink 确认异常来自本次握手调用的 `CreatePayloadAsync`，Warning 6101 只记录固定模板、安全的异常类别和 `FailureId`，不把异常对象交给日志框架。显式调用 `ConnectAsync` 仍可收到原异常或包含它的集群异常。应用、服务宿主和第三方组件自行记录这些异常时，须自行处理敏感信息。

```csharp
builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(
    cancellationToken => ValueTask.FromResult<ReadOnlyMemory<byte>>(tokenBytes)));
```

## 握手和元数据限制

在两端用 `UseProtocol(...)` 配置 [Protocol v3](protocol-v3.md) 的本地限制。默认 `HandshakeTimeout` 为 10 秒。连接池中每次拨号都要握手，反向 RPC 也有独立握手。传输建连、TLS 协商、RPC 握手和业务请求分别计时。

`SharpLinkProtocolOptions.MaxMetadataBytes` 默认 16 KiB。下表中的每一块数据单独受限。

| 数据 | 计量方式 |
| --- | --- |
| 握手凭据 | 每次握手按原始凭据字节计算。提交方在发送前检查，接收方在调用认证提供程序前检查。 |
| 请求元数据 | 每次请求按编码后的元数据块计算，包含条目数量和键值长度字段。流中的每个元素不重复携带这份元数据。 |
| 响应头或流尾部元数据 | 单次响应上的头或输出流结束时的尾部，分别按编码后的元数据块计算。 |

元数据块不含外层帧头和块长度字段。双方协商帧长上限，本地 `MaxMetadataBytes` 不随对方的值增加。凭据和契约声明还必须装入握手帧。默认帧载荷上限为 4 MiB。缩小帧长或增加凭据大小都会减少握手可携带的契约数量。

`MaxHandshakeBindEntries` 默认 256，可设为 0 至 65,535。握手中请求绑定的契约数与反向服务摘要数之和不能超过此值，请求绑定的方法总数也不能超过此值。发送方按本端限制和帧空间选取条目，未装入的正向声明留到握手后处理。设为 0 会停用握手附带的绑定。请对齐双方配置，接收方会拒绝超过本端限制的握手。

本地凭据超限报 `ResourceExhausted`。设置超限的 `RpcProxyOptions.Metadata` 会在创建代理时抛出 `ArgumentOutOfRangeException`。发送请求或设置响应元数据时触发本地大小上限报 `ResourceExhausted`，未协商元数据支持时发送请求元数据报 `Unimplemented`。对端收到超限数据可按协议错误处理，调用方不一定收到相同错误码。详见[协议默认值](limits-and-tuning.md#protocol-默认值)。

## Server 认证

```csharp
serverBuilder
    .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, cancellationToken) =>
        ValueTask.FromResult(Validate(request.Payload))))
    .RequireAuthentication();
```

若调用 `RequireAuthentication()` 却未注册 provider，`Build()` 立即失败。已配置的 provider 若拒绝，握手不会成功。请根据业务对身份的要求选择认证结果。

- 返回 `SharpLinkAuthenticationResult.Authenticate(context)` 会为本方向的连接保存不可变身份。
- 返回 `SharpLinkAuthenticationResult.Success` 表示认证成功，但不提供身份。要求 subject、tenant 或 scope 的业务应由 provider 返回相应身份，不能只依赖 `RequireAuthentication()`。
- 返回 `SharpLinkAuthenticationResult.Reject(code, message)` 会以具体错误码拒绝。不要在对端可见的消息中包含内部异常、SQL、证书或 token。

原始凭据是握手输入，不作为连接身份保存，也不传入调用 Metadata。`SharpLinkAuthenticationContext` 的 scope、claim 及授权 helper 的 tenant 比较区分大小写。可指定 `ExpiresAt`，省略则没有框架可检查的到期时间。

Server 在握手及新 RPC 进入服务时检查到期时间（UTC）。接收端使用自己的 `TimeProvider.GetUtcNow()`，默认使用系统 UTC。正向凭据由监听端检查，包括选择 Peer 和通过缓存代理发起反调时的检查。独立的反向凭据由拨号端检查。当前时刻等于 `ExpiresAt` 即视为过期。

已过期的凭据不能启动新业务调用。有响应的调用报 `AuthenticationExpired`，OneWay 不增加回执。到期本身不会主动关闭连接、取消已接受的业务流或重新授权每个流消息。框架不会定期向 provider 查询撤销状态。

已建立的连接不会原地刷新身份。重连或滚动替换会在**新**物理连接上获取凭据并重新握手，旧连接上已接受的调用可以排空。滚动替换不是即时撤销。动态契约/manifest 换代改变契约路由，不更新已建立的应用身份。见 [Session 配置生命周期](limits-and-tuning.md#session-配置生命周期与运行时更新)。

## 双向认证

[Peer RPC](peer-rpc.md) 允许监听端通过已建立的连接调用拨号端的显式服务。普通 `UseAuthenticator` 只配置正向握手。反向调用另行配置以下两项。

| 位置 | 配置 | 作用 |
| --- | --- | --- |
| 监听端 | `UsePeerAuthenticator(SharpLinkAuthenticator.CreateClient(...))` | 提交监听端自己的凭据，并启用 Peer 协商 |
| 拨号端 | `UsePeerAuthenticator(SharpLinkAuthenticator.CreateServer(...))` | 对通过 `AddService<T>()` 暴露的服务强制验证监听端凭据 |

拨号端未配置反向验证器时，正向认证成功也不能为反向服务提供监听端身份。需要双向验证的应用应同时配置两端并等待反向就绪。反向握手失败时，监听端不会登记可用会话，物理连接也会断开。

监听端按正向身份的 `Subject` 选择 `PeerId`，不会自动混入租户。不同租户可能有同名设备时，请使用租户内外均唯一的主体标识。将请求回送到原连接可按注入的 `call.SessionId` 精确查找。匿名连接也能被这样定位，因此业务仍需检查授权。正向身份到期后，监听端不再选取该会话，并在发送新反向请求时检查到期时间。反向身份的到期检查由拨号端执行。详见[会话选择](peer-rpc.md#选择会话)。

## 服务端授权

服务实现接收 `SharpLinkCallContextValue call = default`，服务端拦截器从 `context.Call` 取值。可将该值显式传给以下授权方法。

- `SharpLinkAuthorization.GetRequiredAuthentication(in call)`
- `RequireActiveToken(in call)`
- `RequireScope(in call, "orders.read")`
- `RequireTenant(in call, "tenant-a")`

`RequireActiveToken(in call)` 默认沿用接收端的 UTC 时钟，显式传入 `now` 时以该值为准。单独调用 `SharpLinkAuthenticationContext.IsExpired()` 仍使用系统 UTC。

没有身份时返回 `AuthenticationRejected`，`RequireActiveToken(in call)` 发现过期时返回 `AuthenticationExpired`，scope 或 tenant 不符时返回 `AuthorizationDenied`。单独调用 `RequireScope()` 或 `RequireTenant()` 不检查凭据到期或撤销状态。授权应在业务副作用前完成。需要即时撤销或逐消息授权的应用必须实现自己的策略。可参考[认证与授权示例](../demo/Security/Program.cs)。

## 契约信息的访问权限

原生契约查询默认关闭。只有发布方调用 `EnableSchemaIntrospection(...)`、明确列入允许清单，且服务提供可发现的生成描述时，调用方才能查询该契约。使用 `[SharpLinkDiscoverable]` 标记需要发布描述的契约。以下代码假定 `IOrders` 已注册。

```csharp
serverBuilder.EnableSchemaIntrospection(options =>
{
    options.Allow<IOrders>();
    options.Authorize = identity => identity.HasScope("orders.schema.read");
});
```

`Allow<T>()` 按具体契约类型匹配，`Allow(contractId)` 则会跟随该 ID 的当前注册版本。每次查询都需要未过期的身份以及同步的 `Authorize` 检查。只返回 `SharpLinkAuthenticationResult.Success` 不提供所需身份。检查返回 `false` 或抛出异常时，查询会收到 `AuthorizationDenied`。查询权限和调用权限分别配置。服务端仍需检查业务方法的授权。

## TLS

普通 TCP 重载不会自动启用 TLS。Client 也不会自动发送应用认证凭据。TCP 的 TLS 重载在 SharpLink 握手前完成 TLS。未提供自定义验证回调时，Client 使用 .NET 的信任链和目标主机名验证来验证服务端。mTLS 则需在 Server 上显式要求并验证客户端证书。启用 `ClientCertificateRequired` 后，未提供客户端证书的连接不能进入 SharpLink 握手。不要为生产连接使用放宽默认校验的回调。TLS 协商超时与 RPC 握手超时独立。

Server 的 `UseTcp(port)` 默认只监听 loopback。内置 TCP 监听器绑定非 loopback 地址时，`Build()` 分别检查是否强制 TLS 加密、是否调用 `RequireAuthentication()`。缺少哪项保护，就需要单独做出该项显式例外。一项例外不自动允许另一项。生产跨主机默认选择强制 TLS、`UseAuthenticator(...)` 和 `RequireAuthentication()`。仅注册 provider 不表示声明必须认证。仅使用 TLS（含 mTLS）也不启用 SharpLink 应用身份或逐调用授权。不要把证书主体自动当成应用 claim。需要两者绑定时由应用明确校验。

同机 IPC 的 OS 权限也不代替应用认证。不同 transport 的权限、例外边界和配置示例见 [传输与部署](transports.md)。

## 原始结构体序列化边界

4.0 中，自动选择 `UnsafeBlitCodec<T>` 需要对应的生成工厂和 ABI 约束。这个编解码器直接发送结构体的内存表示，其中包含字段之间的填充字节。使用原生互操作、`stackalloc`、`Unsafe.SkipInit` 或复用缓冲区时，填充字节可能带有不属于当前业务的数据。

跨越机密边界时，请使用按字段编码的自定义 Codec 或 Adapter。不要依赖 `new T()`、`default`、逐字段赋值或调用前清理填充字节来保证线上表示。生成代码或代理复制结构体时，填充字节可能变化。背景见 [UnsafeBlit 填充字节评估](unsafe-blit-padding-security.md)。

## 对端可见的错误

应用按 `SharpLinkException.Code` 和该 Code 下的 `DetailCode` 分支，不解析 `Message`。控制面的结构化 Result 使用自己的 `FailureCode`，不是远端 RPC 错误。详见 [错误细节](error-details.md)。

默认 mapper 会把普通业务异常映射成 `Internal` 和安全消息，不发送内部异常对象或堆栈。默认关闭的 `EnableDetailedErrors()` 只会让内置 mapper 在这类响应中使用原异常的消息，仅用于可信开发环境。它不是日志开关。

显式抛出的 `SharpLinkException`、自定义 `IRpcExceptionMapper` 返回的异常，以及认证 provider 的 `Reject(code, message)`，都可能把应用指定的消息发给对端，即使详细错误关闭。自定义 mapper 必须返回已定义且非 `Unknown` 的错误码。只提供可公开的短消息。不要包含凭据、个人数据或内部诊断。协议按 `MaxErrorMessageBytes` 限制 UTF-8 字节数，截断不能代替脱敏。

## 日志与遥测安全

- Server 认证 provider 抛异常时，生产日志的限流警告只带异常类型和失败编号。其他路径（例如 Client 后台连接失败、OneWay 执行失败、mapper 自身抛错）仍可能把异常对象交给已配置的 `ILogger`。裸 Builder 默认不输出日志。使用 Hosting 或自定义 provider 时，请限制日志访问，并在导出前筛选异常和字段。
- SharpLink 自己的 RPC Activity 记录调用标识、状态和异常类型，不自动附加异常正文、堆栈、凭据、认证 claims 或请求 Metadata。Telemetry detail 模式不是脱敏配置。应用、interceptor 或 exporter 添加的信息仍需自行筛选。
- 不记录 AnonymousPipe handle、握手 payload 或 token。给日志、Activity 或指标增加 endpoint 属性、Metadata、claim 等字段时，只选允许公开的字段，并控制基数。故障报告优先使用有界、脱敏的 [Client support snapshot](troubleshooting.md#导出-client-support-snapshot)，不要拼入原始异常或业务对象。
