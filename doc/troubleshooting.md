# 故障排查

## Build 失败

- 出现 `SHARPLINKxxx` 时，先按生成器诊断检查契约、DTO 和服务签名。发布项目的公开 API 缺少 XML 文档会触发 `CS1591`。
- 生成类型找不到 Abstractions 时，确认契约项目使用匹配的 `SharpLink.Sdk` 4.0，且未排除其 Abstractions 依赖。可对照[独立契约项目](../demo/SeparatedContracts/SeparatedContracts.csproj)。直接使用 Runtime 类型的业务项目需显式引用 `SharpLink.Runtime` 或相应 Client、Server 应用包。
- 找不到客户端构建器时，导入 `SharpLink.Client` 并使用 `SharpLinkClientBuilder`。构建前选择 `UseRequestTimeout()`、`UseRequestTimeout(timeout)` 或 `DisableRequestTimeout()`。
- 找不到 `GetLocalContract<T>()`、`IRpcContractChannel` 或手写 Manifest 所需的类型时，导入 `SharpLink.Abstractions.Generated`。版本协调和灰度路由类型位于 `SharpLink.Abstractions.Versioning`。其他扩展请对照[高级扩展的命名空间](migration.md#检查高级扩展的命名空间)。
- 遇到 `IncompatibleManifest` 或生成 API 不匹配时，检查实际加载的生成程序集和插件路径。4.0 要求 Generated API 6，ABI 标识必须精确匹配 `sharplink-4.0-api6-route64-schema-v1`。统一 SDK、Generator、Abstractions、Runtime 与应用包版本，清理旧构建和发布输出，重新生成契约、服务及插件。详见[迁移到 4.0](migration.md)。

## Client 无法 Ready

- 确认传输地址、TLS 证书和目标主机名。TLS 和 RPC 握手默认分别超时 10 秒。连接两端均须支持 [Protocol v3](protocol-v3.md)。旧协议不会自动回退。
- 检查每次拨号得到的凭据、必需契约、握手条目数和帧大小。任一 `RequireContract<T>()` 声明无法绑定都可能让这条连接无法就绪。详见[握手和元数据限制](security.md#握手和元数据限制)。
- 使用 `StartAsync()` 时，本地启动可以先完成。等至少一条连接可用时调用 `WaitForReadyAsync()`。集群需要多个端点就绪时调用 `WaitForReadinessAsync(minimumReadyEndpoints, ct)`。静态集群的目标为 `MinReadyEndpoints` 和端点数中的较小值，不能超过 `MaxConnections`。
- 动态解析器可以接受空快照。此时 `ConnectAsync` 可能成功，但 `GetReadinessSnapshot().MeetsTarget` 为 `false`。重复端点 ID 或超过 `MaxEndpoints` 的无效快照会被拒绝，客户端继续使用上一次接受的快照。
- 正向连接可用时，反向服务可能仍在握手。检查拨号端是否显式调用 `AddService<T>()`，监听端是否启用 [Peer RPC](peer-rpc.md)，以及监听端能否通过独立的反向认证。等待 `OnPeerConnected` 后再反调，重连后重新获取会话。
- 断线恢复慢时，检查[重连策略](client-reconnect-policy.md)、连接和解析器指标、认证失败事件及结构化日志。重连等待与单次 RPC 的重试间隔独立。

## 调用失败 code

按 `SharpLinkException.Code` 及对应的 `DetailCode` 判断错误。请勿依赖消息文本，参见[错误细节](error-details.md)。

| 错误码 | 优先检查 |
| --- | --- |
| `InvalidArgument` | 本地或业务参数是否符合要求 |
| `FailedPrecondition` | 必需契约是否存在、契约指纹是否匹配、远端版本是否符合等待条件 |
| `DeadlineExceeded` | 方法超时、父调用剩余时间、按需绑定及排队耗时 |
| `Cancelled` | 调用方取消令牌、流消费者是否提前结束 |
| `ResourceExhausted` | 发送队列、待响应请求、流、调用并发、接入控制和消息大小上限 |
| `Unavailable`、`ConnectionClosed` | 是否有可选连接，旧会话是否已退役。若启用了显式准备要求，确认当前路由仍可用。只有幂等 Unary 可配置重试。 |
| `AuthenticationRejected`、`AuthenticationExpired`、`AuthorizationDenied` | 对应方向的认证结果、凭据有效期、租户和权限 |
| `ProtocolViolation` | 连接双方协议版本、握手限制和帧格式 |
| `DataLoss` | 业务载荷编码、可空性、UTF-8、长度或 Codec 是否完整消费输入 |
| `Internal` | 服务端日志中的业务异常和映射错误，避免把敏感详情发给对端 |

## Streaming 卡住或内存增长

- 使用 `await foreach` 持续消费输出，提前退出时释放枚举器。
- 查看流和连接的接收窗口、发送队列与消费者速度。发送端可能正在等待对端返还信用。自定义传输必须保留提交顺序，流结束帧不能越过同一流的数据帧。
- 自定义 Codec 或提供程序不得在操作结束后保留框架借出的输入或写入器。
- 断线不会迁移在途流。若业务需要恢复传输，应用应保存进度并在新连接上重新发起请求。

## Stop 卡住

- 服务实现应观察 `CancellationToken`。强制停止不能终止不配合取消的用户代码。检查长时间运行的方法、解析器监听、拦截器和自定义传输能否及时退出。
- `server.StopAsync(gracefulTimeout, ct)` 的 `ct` 只取消调用方的等待。排空期结束后还可能执行资源清理。查看强制结束调用、后台任务、延迟清理和清理超时日志。
- 固定池缩容与滚动刷新时，即使正向空闲，反向排空也可能再等待最多 5 秒。手动 `peer.InitiateGoAwayAsync` 有独立的等待语义。断开后框架不再等待尚未返回的连接通知，应用负责管理通知启动的后台任务。参见[双向排空与迁移](peer-rpc.md#排空与迁移)。

## SharedMemory

- 只用于同用户同机。名称必须一致且不能含路径语义。
- 上次异常退出的 mapping/control 文件只能在确认无 live peer 后清理。
- ring 容量必须是范围内 2 次幂。高 spill/wait 表示容量或消费速度不匹配。

## AnonymousPipe

- offer 一次性使用，handle 不得记录。
- 跨进程在子进程继承后调用 `CompleteHandleTransfer`。
- 同进程请将 `offer.CreateLocalClientTransportFactory()` 交给 `clientBuilder.UseTransport(...)`。工厂接管句柄后，由连接负责清理。不要把两个原始句柄字符串交给同进程客户端。详见[匿名管道](transports.md#anonymouspipe)。

## 导出 Client support snapshot

仅靠错误码、Activity 或指标难以定位问题时，可导入 `SharpLink.Client`，从当前客户端导出有大小限制的脱敏诊断快照。

```csharp
var snapshot = client.GetDiagnosticSnapshot();
var json = client.ExportDiagnosticSnapshotJson();
File.WriteAllText("sharplink-support.json", json);
```

默认导出只包含 package/runtime、有效的非敏感配置、readiness、脱敏 endpoint/connection ordinal、协议协商摘要、TLS protocol/cipher enum、以及已有 pending/send-queue/stream owner 的当前计数。它不会导出 endpoint 地址/id/metadata、RPC payload/DTO、`SharpLinkMetadata`、异常 message/data、环境变量、命令行、connection string、token/key/cookie/callback。endpoint/connection 明细有数量上限，并显式报告 total/captured/truncated。JSON 还有独立 UTF-8 大小硬上限。

默认最多收集 32 个端点和 64 条连接的明细，JSON 最大为 256 KiB。需要更小的附件时可在导出前收紧上限。

```csharp
var json = client.ExportDiagnosticSnapshotJson(new SharpLinkClientSupportSnapshotOptions
{
    MaxEndpoints = 8,
    MaxConnections = 16,
    MaxJsonBytes = 128 * 1024
});
```

support snapshot 是 point-in-time weakly-consistent 诊断视图，不是请求历史。它不会为了诊断在每次 RPC 上追加事件或保留业务对象。若问题涉及凭据泄漏、安全边界或你怀疑某个自定义类型的 `ToString()`/序列化器会暴露秘密，不要把额外对象拼进该 JSON，改走 private security report。

## 收集证据

报告 exact commit、OS/arch、.NET SDK/runtime、transport、配置、复现命令、结构化 code、Activity/metric/log 和最小可复现。优先附上 `ExportDiagnosticSnapshotJson()` 生成的脱敏 support snapshot。性能问题还需固定 payload/concurrency/duration，并与同机交替基线对比。