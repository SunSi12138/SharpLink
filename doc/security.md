# 安全

SharpLink 把传输机密性、连接认证和逐调用授权分开。生产部署通常同时使用 TLS 与认证；只启用认证不会加密凭据。

## Client 凭据

`ISharpLinkClientAuthenticator.CreatePayloadAsync` 为每次物理连接尝试返回一个有界 opaque payload。回调可读取短期 token，但不得记录 token 或长期缓存已过期凭据。

```csharp
builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(
    cancellationToken => ValueTask.FromResult<ReadOnlyMemory<byte>>(tokenBytes)));
```

payload 与 metadata 共享独立的配置上限概念，默认认证 payload 上限由 `MaxMetadataBytes` 的 16 KiB 默认值约束。凭据过大或 provider 失败会终止握手，不会进入业务协议。

## Server 认证

```csharp
serverBuilder
    .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, cancellationToken) =>
        ValueTask.FromResult(Validate(request.Payload))))
    .RequireAuthentication();
```

若调用 `RequireAuthentication` 却未注册 provider，`Build()` 立即失败。provider 返回：

- `Authenticate(context)`：成功并保存 immutable identity context。
- `Success`：成功但没有 identity；不适合后续授权。
- `Reject(code, message)`：使用具体错误 code 拒绝。不要把内部异常、SQL、证书或 token 内容放入 peer-facing message。

认证 context 会规范化 scope、按 ordinal 比较 claim/tenant，并可带 `ExpiresAt`。它在连接握手时建立。长连接不会自动刷新 token；如果调用到达服务实例解析阶段时凭据已经过期，服务端会在取得实例前拒绝。带响应的调用返回 `AuthenticationExpired`；OneWay 不增加回执。客户端需要用有效凭据建立新连接。

## 服务端授权

服务实现或 Server Interceptor 可使用：

- `SharpLinkAuthorization.GetRequiredAuthentication()`
- `RequireActiveToken()`
- `RequireScope("orders.read")`
- `RequireTenant("tenant-a")`

失败分别映射到 `AuthenticationRejected`、`AuthenticationExpired` 或 `AuthorizationDenied`。授权必须在业务副作用前完成。`demo/Security` 同时证明 token、subject、tenant、scope 和 expiry 检查。

## TLS

普通 TCP 重载不会自动启用 TLS；Client 也不会自动发送应用认证凭据。TCP 的 TLS 重载在 SharpLink 握手前完成 TLS；未提供自定义验证回调时，Client 使用 .NET 的信任链和目标主机名验证来验证服务端。mTLS 则需在 Server 上显式要求并验证客户端证书；启用 `ClientCertificateRequired` 后，未提供客户端证书的连接不能进入 SharpLink 握手。不要为生产连接使用放宽默认校验的回调。TLS 协商超时与 RPC 握手超时独立。

Server 的 `UseTcp(port)` 默认只监听 loopback。内置 TCP 监听器绑定非 loopback 地址时，`Build()` 分别检查是否强制 TLS 加密、是否调用 `RequireAuthentication()`。缺少哪项保护，就需要单独做出该项显式例外；一项例外不自动允许另一项。生产跨主机默认选择强制 TLS、`UseAuthenticator(...)` 和 `RequireAuthentication()`。仅注册 provider 不表示声明必须认证；仅使用 TLS（含 mTLS）也不启用 SharpLink 应用身份或逐调用授权。不要把证书主体自动当成应用 claim；需要两者绑定时由应用明确校验。

同机 IPC 的 OS 权限也不代替应用认证。不同 transport 的权限、例外边界和配置示例见 [传输与部署](transports.md)。

## 原始结构体序列化边界

3.0 中只有具有生成 ABI requirement 的 UnsafeBlit factory 会自动选择 `UnsafeBlitCodec<T>`；未注册 unmanaged 类型不再反射回退。该 Codec 直接发送 `T` 的 managed representation，因此结构体 padding 也会进入 wire payload。对 unsafe、native interop、`stackalloc`、`Unsafe.SkipInit`、复用 native/pooled storage 等来源，padding 可能包含非逻辑状态并跨越机密边界。

测试环境中普通 managed construction 的 padding 曾观测为零，但这不是 C#/.NET 表示契约，也不能把 `new T()`、`default` 或“已赋值所有逻辑字段”当作 padding sanitizer。机密边界上的可靠支持路径是绑定使用 field-wise/non-raw representation 的自定义 Codec/Adapter。只有当被清理的 storage 本身就是随后直接交给 raw blit 的那份 representation，且中间不存在依赖 padding 内容保持不变的 struct copy 时，完整 representation sanitization 才能作为有效控制；对可能先经过 generated/proxy value copy 的普通调用方值，不应把 caller-side padding 清理当作受支持的机密性保证。完整威胁模型、复现、性能数据与 2.x 产品决策见 [UnsafeBlit padding 安全评估](unsafe-blit-padding-security.md)。

## 日志与遥测安全

- AnonymousPipe handles、authentication payload、原始 token 不得记录。
- endpoint attributes、metadata、claim 和异常消息进入日志/Activity 前做 allowlist 和低基数处理。
- 默认业务异常只返回 `Internal` 安全消息；只有明确 `EnableDetailedErrors` 才包含服务异常详情，生产默认不要启用。
- 自定义 `IRpcExceptionMapper` 必须返回具体、已定义且非 `Unknown` 的 code。
