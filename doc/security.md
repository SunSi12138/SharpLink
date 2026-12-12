# 安全

SharpLink 把传输机密性、连接认证和逐调用授权分开。生产部署通常同时使用 TLS 与认证；只启用认证不会加密凭据。

## Client 凭据

`ISharpLinkClientAuthenticator.CreatePayloadAsync` 为每次物理连接的 RPC 握手返回不透明字节。回调可获取短期凭据；返回的字节应在握手发送期间保持稳定。不要记录凭据，也不要把握手凭据放进调用 Metadata。

凭据提供者也不要把令牌、密钥或认证载荷写入异常消息、内部异常、异常数据或自己的日志。SharpLink 只收紧自身的后台连接失败日志：确认是本次握手调用 `CreatePayloadAsync` 抛出的异常时，Warning 6101 只记录固定模板、安全的异常类别和 `FailureId`，不把异常对象交给日志框架。显式调用 `ConnectAsync` 仍可收到原异常或包含它的集群异常。应用、服务宿主和第三方组件自行记录这些异常时，须自行处理敏感信息。

```csharp
builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(
    cancellationToken => ValueTask.FromResult<ReadOnlyMemory<byte>>(tokenBytes)));
```

`SharpLinkProtocolOptions.MaxMetadataBytes` 默认 16 KiB，是两类数据共用的**配置值**，不是累计额度：

| 数据 | 按什么计量 |
| --- | --- |
| 握手认证 payload | 每次物理连接握手，按原始凭据字节计算。Client 在发送前检查，Server 在调用认证 provider 前检查。 |
| RPC 请求 Metadata | 每次请求，按编码后的 Metadata 块计算，含条目数量和键值长度字段，不含外层帧头或 Metadata 块长度字段。它跟随请求，不是流中每个 item 的 Metadata，也不建立连接身份。 |

两端在 Build 时各自固定上限，并受适用的帧长限制。Metadata **支持能力**会在握手中协商，大小上限不会；调高 Client 不会放宽 Server。

Client 本地凭据超限报 `ResourceExhausted`。`RpcProxyOptions.Metadata` 超限会在创建代理时被拒绝；发送时触发本地上限报 `ResourceExhausted`，未协商 Metadata 支持报 `Unimplemented`。Server 接收端超限按协议错误处理，不承诺 Client 收到相同错误码。见 [Protocol 默认值](limits-and-tuning.md#protocol-默认值)。

## Server 认证

```csharp
serverBuilder
    .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, cancellationToken) =>
        ValueTask.FromResult(Validate(request.Payload))))
    .RequireAuthentication();
```

若调用 `RequireAuthentication()` 却未注册 provider，`Build()` 立即失败。已配置的 provider 若拒绝，握手不会成功。它可返回：

- `SharpLinkAuthenticationResult.Authenticate(context)`：成功，并为此物理连接保存不可变身份。
- `SharpLinkAuthenticationResult.Success`：认证成功，但不提供身份。要求 subject、tenant 或 scope 的业务应由 provider 返回相应身份，不能只依赖 `RequireAuthentication()`。
- `SharpLinkAuthenticationResult.Reject(code, message)`：以具体错误码拒绝。不要在对端可见的消息中包含内部异常、SQL、证书或 token。

原始凭据是握手输入，不作为连接身份保存，也不传入调用 Metadata。`SharpLinkAuthenticationContext` 的 scope、claim 及授权 helper 的 tenant 比较区分大小写；可指定 `ExpiresAt`，省略则没有框架可检查的到期时间。

Server 在握手及新 RPC 进入服务时检查到期时间（UTC）。已过期的凭据不能启动新业务调用；有响应的调用报 `AuthenticationExpired`，OneWay 不增加回执。到期本身不会主动关闭连接、取消已接受的业务流或重新授权每个流消息。框架不会定期向 provider 查询撤销状态。

已建立的连接不会原地刷新身份。重连或滚动替换会在**新**物理连接上获取凭据并重新握手，旧连接上已接受的调用可以排空。滚动替换不是即时撤销；动态契约/manifest 换代改变契约路由，不更新已建立的应用身份。见 [Session 配置生命周期](limits-and-tuning.md#session-配置生命周期与运行时更新)。

## 服务端授权

服务实现接收 `SharpLinkCallContextValue call = default`，Server Interceptor 从 `context.Call` 取值。显式传入该值：

- `SharpLinkAuthorization.GetRequiredAuthentication(in call)`
- `RequireActiveToken(in call)`
- `RequireScope(in call, "orders.read")`
- `RequireTenant(in call, "tenant-a")`

没有身份时返回 `AuthenticationRejected`，`RequireActiveToken(in call)` 发现过期时返回 `AuthenticationExpired`，scope 或 tenant 不符时返回 `AuthorizationDenied`。单独调用 `RequireScope()` 或 `RequireTenant()` 不检查凭据到期或撤销状态。授权应在业务副作用前完成；需要即时撤销或逐消息授权的应用必须实现自己的策略。`demo/Security` 同时证明 token、subject、tenant、scope 和 expiry 检查。

## TLS

普通 TCP 重载不会自动启用 TLS；Client 也不会自动发送应用认证凭据。TCP 的 TLS 重载在 SharpLink 握手前完成 TLS；未提供自定义验证回调时，Client 使用 .NET 的信任链和目标主机名验证来验证服务端。mTLS 则需在 Server 上显式要求并验证客户端证书；启用 `ClientCertificateRequired` 后，未提供客户端证书的连接不能进入 SharpLink 握手。不要为生产连接使用放宽默认校验的回调。TLS 协商超时与 RPC 握手超时独立。

Server 的 `UseTcp(port)` 默认只监听 loopback。内置 TCP 监听器绑定非 loopback 地址时，`Build()` 分别检查是否强制 TLS 加密、是否调用 `RequireAuthentication()`。缺少哪项保护，就需要单独做出该项显式例外；一项例外不自动允许另一项。生产跨主机默认选择强制 TLS、`UseAuthenticator(...)` 和 `RequireAuthentication()`。仅注册 provider 不表示声明必须认证；仅使用 TLS（含 mTLS）也不启用 SharpLink 应用身份或逐调用授权。不要把证书主体自动当成应用 claim；需要两者绑定时由应用明确校验。

同机 IPC 的 OS 权限也不代替应用认证。不同 transport 的权限、例外边界和配置示例见 [传输与部署](transports.md)。

## 原始结构体序列化边界

3.0 中只有具有生成 ABI requirement 的 UnsafeBlit factory 会自动选择 `UnsafeBlitCodec<T>`；未注册 unmanaged 类型不再反射回退。该 Codec 直接发送 `T` 的 managed representation，因此结构体 padding 也会进入 wire payload。对 unsafe、native interop、`stackalloc`、`Unsafe.SkipInit`、复用 native/pooled storage 等来源，padding 可能包含非逻辑状态并跨越机密边界。

测试环境中普通 managed construction 的 padding 曾观测为零，但这不是 C#/.NET 表示契约，也不能把 `new T()`、`default` 或“已赋值所有逻辑字段”当作 padding sanitizer。机密边界上的可靠支持路径是绑定使用 field-wise/non-raw representation 的自定义 Codec/Adapter。只有当被清理的 storage 本身就是随后直接交给 raw blit 的那份 representation，且中间不存在依赖 padding 内容保持不变的 struct copy 时，完整 representation sanitization 才能作为有效控制；对可能先经过 generated/proxy value copy 的普通调用方值，不应把 caller-side padding 清理当作受支持的机密性保证。完整威胁模型、复现、性能数据与 2.x 产品决策见 [UnsafeBlit padding 安全评估](unsafe-blit-padding-security.md)。

## 对端可见的错误

应用按 `SharpLinkException.Code` 和该 Code 下的 `DetailCode` 分支，不解析 `Message`。控制面的结构化 Result 使用自己的 `FailureCode`，不是远端 RPC 错误。详见 [错误细节](error-details.md)。

默认 mapper 会把普通业务异常映射成 `Internal` 和安全消息，不发送内部异常对象或堆栈。默认关闭的 `EnableDetailedErrors()` 只会让内置 mapper 在这类响应中使用原异常的消息，仅用于可信开发环境；它不是日志开关。

显式抛出的 `SharpLinkException`、自定义 `IRpcExceptionMapper` 返回的异常，以及认证 provider 的 `Reject(code, message)`，都可能把应用指定的消息发给对端，即使详细错误关闭。自定义 mapper 必须返回已定义且非 `Unknown` 的错误码。只提供可公开的短消息；不要包含凭据、个人数据或内部诊断。协议按 `MaxErrorMessageBytes` 限制 UTF-8 字节数，截断不能代替脱敏。

## 日志与遥测安全

- Server 认证 provider 抛异常时，生产日志的限流警告只带异常类型和失败编号。其他路径（例如 Client 后台连接失败、OneWay 执行失败、mapper 自身抛错）仍可能把异常对象交给已配置的 `ILogger`。裸 Builder 默认不输出日志；使用 Hosting 或自定义 provider 时，请限制日志访问，并在导出前筛选异常和字段。
- SharpLink 自己的 RPC Activity 记录调用标识、状态和异常类型，不自动附加异常正文、堆栈、凭据、认证 claims 或请求 Metadata。Telemetry detail 模式不是脱敏配置；应用、interceptor 或 exporter 添加的信息仍需自行筛选。
- 不记录 AnonymousPipe handle、握手 payload 或 token。给日志、Activity 或指标增加 endpoint 属性、Metadata、claim 等字段时，只选允许公开的字段，并控制基数。故障报告优先使用有界、脱敏的 [Client support snapshot](troubleshooting.md#导出-client-support-snapshot)，不要拼入原始异常或业务对象。
