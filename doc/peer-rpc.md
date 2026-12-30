# 在同一条连接上双向调用

设备可以主动连接中心，再让中心通过这条连接调用设备上的服务。设备无需开放监听端口。SharpLink 的 Peer RPC 保留两种建连角色，拨号端负责外连和重连，监听端负责接入和选择对端。连接建立后，两个方向可独立发起调用，每个方向都有自己的服务契约、授权和超时。两者共用同一条物理连接。

## 运行示例

在仓库根目录运行 [PeerRpc 示例](../samples/PeerRpc/Program.cs)。项目使用仓库源码和本地生成器，目标框架为 `net10.0`。请使用符合 [global.json](../global.json) 的 SDK。

```sh
dotnet run --project samples/PeerRpc/PeerRpc.csproj
```

示例在一个进程中启动两个端点，监听本机回环地址的随机端口。预期输出为 `sensor-7 morning 21,22,23`。

| 顺序 | 调用方 | 接收方 | 操作 |
| --- | --- | --- | --- |
| 1 | 设备 | 中心 | 调用 `IHub.ReportAsync`，请求元数据中带有批次名 `morning` |
| 2 | 中心 | 发起请求的设备 | 按当前请求的 `SessionId` 找到原连接，在报告请求尚未返回时调用 `ISensor.ReadAsync` |
| 3 | 设备 | 中心 | 依次返回 21、22、23，结束输出流 |
| 4 | 中心 | 设备 | 返回包含设备身份、批次名和读数的报告 |

[Services.cs](../samples/PeerRpc/Services.cs) 给出了两个契约及其实现。在自己的项目中，两个端点都需要能看到生成的契约。引用同版本的 `SharpLink.Sdk`、`SharpLink.Client` 和 `SharpLink.Server`。拨号端的 `AddService` 等扩展方法由 Server 包提供，命名空间为 `SharpLink.Client`。

## 启用双向调用

拨号端用 `SharpLinkClientBuilder.AddService<ISensor>(sensor)` 注册反向服务。监听端用 `SharpLinkServerBuilder.AddService<IHub>(hub)` 注册正向服务，再调用 `EnablePeerRpc()` 或 `OnPeerConnected(...)`。监听端配置 `UsePeerAuthenticator(...)`、`AddPeerInterceptor(...)`、`UsePeerInboundConcurrency(...)` 或 `UsePeerRetry(...)` 也会启用 Peer 协商。只在监听端调用 `AddService` 不会开启反向调用。

双方都启用后，[Protocol v3](protocol-v3.md) 才会协商反向调用能力。拨号端至少要注册一个反向服务，单独配置验证器或拦截器不会发起协商。只有一端启用时，仍可使用正向 RPC。监听端没有启用 Peer 时，访问 `server.Peers` 会抛出 `NotSupportedException`。

同一客户端或服务端实例内的连接和服务共用该实例的运行时上下文。Peer 两个方向共用物理连接和最终发送队列。一个方向的路由授权不能在另一个方向上使用。

监听端的反向客户端和拨号端的反向服务都按物理连接创建独立的运行时上下文，沿用本端的 `TimeProvider`、流控设置和 `MaxPooledDtoSnapshotBytes`。将预算设为 0 会同时关闭本端正向和反向的 DTO 快照留存。非零预算按上下文独立计算，池之间不共享额度。例如本端预算为 1 MiB，有两条反向连接时，正向上下文和两个反向上下文各有 1 MiB 的留存预算。正在使用的快照不计入留存预算。

注册时请显式传入契约类型，例如 `AddService<ISensor>(new Sensor())`。省略类型参数时，编译器可能推断出实现类，运行时将找不到对应的生成契约。服务实例归应用所有。同一对象可能同时处理多条连接的回调。请确保它能并发使用，并在相关客户端停止、回调结束后再释放它。

**先确认服务暴露范围。** 监听端使用 `AddService` 或启用 Peer 会关闭自动服务注册。以前依赖自动发现的服务需要逐个调用 `EnableService<T>()`、`ReplaceService<T>(...)` 或 `AddService<T>(...)`。拨号端只暴露显式添加的实例。传入的实例由应用管理，多个并发调用可能共享同一实例。

## 等待反向服务就绪

`client.ConnectAsync` 成功时，反向握手可能仍在进行。需要立即反调时，在监听端启动前注册 `OnPeerConnected`，并像示例一样用有超时的等待取得会话。反向握手失败会断开这条物理连接。若业务必须依赖双向能力，应把收到可用的 Peer 会话纳入业务就绪条件。

- 拨号端可以在正向契约补绑期间验证反向身份。等正向补绑完成、连接加入连接池或替换提交后，拨号端才发布反向服务清单并受理回调。发布前拨号失败或因停机中断时，该连接不会执行反向业务。等待连接发布计入反向握手超时。
- 监听端在反向握手成功后登记会话，再异步执行通知。连接池会产生多次通知。连接在通知执行前已关闭或开始排空时，通知可能被跳过。
- `OnPeerConnected` 接受 `Func<IPeerSession, ValueTask>`。示例只需同步通知等待方，调用 `ready.TrySetResult(peer)` 后返回 `ValueTask.CompletedTask`。异步通知应返回代表整个操作的 `ValueTask`。如果 `RegisterAsync` 返回 `Task`，可写成 `listener.OnPeerConnected(async peer => await RegisterAsync(peer))`。
- 连接有效时，回调中未处理的异常会导致连接断开。断连后框架不等待回调完成。请自行管理回调启动的后台任务，避免长期持有旧会话。
- 反向握手沿用本端的 `HandshakeTimeout`（默认 10 秒）和 `MaxHandshakeBindEntries`（默认 256），帧长受物理连接协商结果限制。

### 反向契约何时能随握手绑定

拨号端在正向握手中用剩余的条目和字节空间捎带已注册服务的摘要。如果拨号端只提供回调服务，可以在其客户端构建器上调用 `DisableImplicitContractBinding()`，为摘要留出空间。此时没有显式声明的正向契约仍可在首次调用时绑定。

监听端在同一条已认证的物理连接上发起反向握手。隐式绑定时，监听端优先请求摘要中契约 ID 和程序集指纹均与本地静态生成契约匹配的项，方法较少的项排在前面。方法签名取自本地。双方仍按各自的配置独立认证，只有拨号端通过反向握手响应或独立 `Bind` 确认的路由才能用于回调。

契约、方法及双向帧预算都足够时，匹配项随一次反向握手取得路由，首次回调无需额外的 `Bind` 往返。摘要可能为空或被截断。未列出的契约仍可按原有顺序参加反向握手，超出预算的项会按实际服务清单走独立绑定。此时等待 Peer 就绪可能需要额外往返。

## 两个方向分别认证

| RPC 方向 | 提交凭据 | 验证凭据并建立本次调用的身份 |
| --- | --- | --- |
| 设备 → 中心 | 设备端 `UseAuthenticator` | 中心端 `UseAuthenticator` 和 `RequireAuthentication()` |
| 中心 → 设备 | 中心端 `UsePeerAuthenticator` | 设备端 `UsePeerAuthenticator` |

两个方向都可用 `SharpLinkAuthenticator.CreateClient` 提交凭据，用 `CreateServer` 验证凭据。配置反向验证器后，验证失败的连接不会发布到对端注册表。只配置正向认证不会要求中心在反向握手中证明身份。示例每次启动独立生成两份临时凭据，只适用于进程内回环演示。跨主机部署请保护传输并独立管理两端凭据，参见[安全配置](security.md)。

示例的中心在 `ReportAsync` 中要求 `report` 权限，设备在 `ReadAsync` 中要求 `read` 权限。身份来自接收端注入的 `SharpLinkCallContextValue.Authentication`。请求元数据可由调用方提供，不能用它决定身份。按需在业务操作前调用 `RequireTenant`、`RequireScope` 和 `RequireActiveToken`，后者负责检查凭据是否已过期。

## 选择会话

要把请求送回发起本次调用的物理连接，使用接收端注入的 `call.SessionId`。即使同一设备开了多条连接，也能准确找到原连接。

```csharp
if (call.SessionId is null ||
    !server.Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "设备连接已关闭");

var sensor = peer.GetProxy<ISensor>();
await foreach (var value in sensor.ReadAsync(cancellationToken, call.ParentDeadline))
    Console.WriteLine(value);
```

要从中心主动发起调用，可按认证身份选择设备。

- `TryGetSession("sensor-7", out var peer)` 在相同 `PeerId` 的活跃会话中轮询。需要查看该身份的所有活跃连接时，调用 `GetSessions("sensor-7")`。
- `PeerId` 取自中心验证设备后返回的 `SharpLinkAuthenticationContext.Subject`，按大小写精确匹配。多租户环境应保证该标识在注册表中唯一，或使用本次调用的 `SessionId`。
- 匿名连接和没有有效 `Subject` 的连接仍可通过连接通知或 `TryGetSessionById` 定位。它们计入 `ActiveSessionCount`，不计入 `ActivePeerCount`。

设备身份设置了 `ExpiresAt` 时，到期后中心看到的 `peer.State` 为 `Draining`，按身份和会话编号都无法再查到这条活跃会话。已缓存的代理也会在发送新反向请求前检查该身份，过期报 `AuthenticationExpired`。反过来，中心提交的反向凭据由设备独立检查，其过期不会直接改变中心注册表中的设备身份。过期不会主动重连或中止已接收的流。

查找成功后连接仍可能断开。通过 `peer.GetProxy<T>()` 创建的代理只使用该物理连接。重连后重新获取会话和代理，重试有副作用的调用前先确认幂等性。

## 按认证身份在多条连接间轮询

4.1 的 `IPeerEndpoint` 适用于同一设备建立多条连接、每次调用都可以重新选连接的场景。引入 `SharpLink.Server` 命名空间即可使用扩展方法 `GetEndpoint`。下例沿用 [PeerRpc 示例](../samples/PeerRpc/Program.cs)的设备身份。该设备具有 `report` 权限，没有租户。可在 `await ready.Task.WaitAsync(ct)` 返回后执行以下代码。

```csharp
var device = server.Peers.GetEndpoint("sensor-7", requiredScope: "report");
var sensor = device.GetProxy<ISensor>();
await foreach (var value in sensor.ReadAsync(ct))
    Console.WriteLine(value);
```

- 每次调用按顺序轮询符合条件的活跃会话。请复用端点或代理，多个代理共用同一端点的轮询位置。端点可以在设备连入前创建，服务契约需已收录在监听端启动时加载的生成清单中。
- `peerId`、`tenantId` 和 `requiredScope` 与监听端验证的设备身份按大小写精确匹配。省略租户只匹配没有租户的身份。省略权限则不额外筛选 scope。同一身份的不同连接可能持有不同权限，需要特定权限时请明确指定。该筛选不代替设备端对中心身份的反向授权。
- 每次选路都排除过期、排空和已关闭的连接。没有匹配项时，调用报 `Unavailable`。新连接就绪后，原代理可直接用于下一次调用。选择后如果绑定失败或连接断开，本次请求不会在其他连接上重试。
- 输出流和双工流在调用方法时选定连接，延迟枚举也不改路。需要让多次调用固定在同一连接上时，用 `device.TryGetSession(out var session)` 选一次，再使用 `session.GetProxy<T>()`。必须回到发起请求的原会话时，仍按 `call.SessionId` 查找。相同认证身份和租户的连接默认[共享父调用剩余时间](#让重入调用共享截止时间)。

## 元数据、取消与流

正向调用可通过 `client.CreateProxy<T>(new RpcProxyOptions { Metadata = metadata }).Service` 发送请求元数据。处理器从 `call.Metadata` 读取。监听端的 `peer.GetProxy<T>()` 当前没有选项参数，需要传给反向服务的业务字段应写进契约。正向请求的元数据和身份不会随反调自动复制。

处理器可以在返回单次响应前调用一次 `call.SetResponseHeaders(...)`，或在结束输出流前调用一次 `call.SetResponseTrailers(...)`。普通客户端可通过调用拦截器中的 `next.Observe()` 读取响应头或流结束后的尾部元数据。反向代理也可在监听端用 `AddPeerInterceptor` 注册调用方观察器，拨号端的同名方法配置反向服务的接收管道。两端均接受 `ISharpLinkInterceptor` 和 `SharpLinkInterceptorRegistration`，按注册顺序装入各自的反向管道。原有 `AddInterceptor` 只影响正向调用。

```csharp
// 仅处理反向调用。监听端改写发出的请求，拨号端改写服务返回的流元素。
listener.AddPeerInterceptor(SharpLinkInterceptorRegistration.Request<int>(
    static (value, _) => Math.Max(0, value)));
dialer.AddPeerInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(
    static (value, _) => Math.Min(100, value)));
```

物理会话代理与按身份选路的代理都使用选中连接的反向管道。多个连接可能并发使用同一个拦截器实例，实例中的可变状态需要同步。

示例把正向调用的 `CancellationToken` 和 `call.ParentDeadline` 分别传给反向方法。即使关闭自动继承，显式传入的父期限仍会限制子调用。取消令牌始终需要单独传递。反向代理的单次请求响应调用（Unary）默认超时为 30 秒。方法上指定的超时会替代默认值，可以长于 30 秒。流式调用和 OneWay 默认不套用这个时长，需用方法超时、父调用截止时间或取消令牌限制等待。

反向调用支持单次响应、OneWay、输入流、输出流、双工流和多个具名输入流。用 `await foreach` 消费输出流，手动取得枚举器时应在提前退出时释放它。长时间运行的服务需要主动观察取消令牌。OneWay 没有业务完成确认。双向调用共享物理带宽和连接故障，避免让两个处理器持有同一把业务锁互相等待。

## 为反向调用启用重试

4.1 的 `SharpLinkServerBuilder.UsePeerRetry()` 让监听端对标记了 `[Idempotent]` 的反向 Unary 调用启用[内置重试](resilience.md)。默认关闭。启用后，遇到 `Unavailable` 或 `ConnectionClosed` 时最多尝试 3 次，包含首次请求。要调整次数和退避时间，可在构建监听端之前配置。

```csharp
listener.UsePeerRetry(options =>
{
    options.MaxAttempts = 2;
    options.InitialBackoff = TimeSpan.FromMilliseconds(25);
    options.MaxBackoff = TimeSpan.FromMilliseconds(100);
});
```

- 参数在配置时校验并复制。`MaxAttempts` 的范围是 1 到 10。省略配置回调或传入 `null` 会保留当前参数，首次配置时使用默认值。拨号端的正向调用单独用 `UseRetry` 或 `UseRetryPolicy` 配置。
- 每次尝试和退避都消耗同一次调用的剩余时间。取消令牌可中止退避。流、OneWay 和未声明幂等的 Unary 只发送一次。
- 通过 `IPeerEndpoint` 调用时只在开始时选择一次会话。重试不会切到同一身份的另一条连接，也不会新建连接。断连后原调用可能已经执行，只有业务允许重复执行时才应标记 `[Idempotent]`。

## 让重入调用共享截止时间

双向协商成功后，两端处理器发出的重入调用默认继承父调用的剩余时间。即使契约没有声明 `SharpLinkParentDeadline` 参数也会继承。入站请求未携带预算时，子调用沿用自己的超时策略。

需要独立设置子调用的期限时，可在相应端点的 `Build` 之前关闭自动继承。再次传入 `true` 可恢复默认行为。此设置只影响本端发出的嵌套调用，单独配置不会启用 Peer 协商或改变服务注册。

```csharp
listener.UsePeerDeadlinePropagation(false); // 中心处理请求时，反调设备不自动沿用父期限。
dialer.UsePeerDeadlinePropagation(false);   // 设备处理回调时，再次调用中心不自动沿用父期限。
```

- 监听端通过原会话反调时自动继承剩余时间。通过同一监听端的另一条连接反调时，只有双方都经过认证、`Subject` 非空白且 `Subject` 与 `TenantId` 分别完全相同才继承。身份比较区分大小写，取自连接认证结果。作用域仍由代理选路和服务授权分别检查。匿名会话互相隔离。
- 拨号端的反向处理器通过同一个客户端实例发起新调用时，自动继承剩余时间。使用连接池时，普通代理仍按原策略选路。需要区分不同监听端的预算时，请使用独立的客户端实例。
- 运行时取自动继承的截止时间、显式 `call.ParentDeadline` 和本次调用选定超时中最早的期限。例如设备给请求 20 秒，中心处理 2 秒再反调，设备收到的预算最多 18 秒。设备又处理 3 秒再调用中心，最多剩 15 秒。延迟枚举输出流也消耗预算。根调用没有截止时间时，需设置方法或客户端超时才能保证有界等待。
- 自动继承跟随 .NET 的 `ExecutionContext`，在处理器及其流执行结束后失效。服务工厂创建实例时不继承触发创建的请求期限，工厂发起反调时请单独设置超时。手动切到不传递执行上下文的工作队列时，请继续显式传递 `call.ParentDeadline`。取消令牌、凭据和元数据始终由调用方单独处理。

## 限制每个对端的入站并发

每条物理连接的每个方向单独计数。下例给中心和设备各保留最多 4 个入站调用槽。

```csharp
listener.UseRuntime(options => options.FlowControl.MaxConcurrentCallsPerConnection = 4);
dialer.UseRuntime(options => options.FlowControl.MaxConcurrentCallsPerConnection = 4);
```

双向重入时，处理中的调用继续占用槽位。满槽后新请求会收到 `ResourceExhausted`，详情为 `PerConnectionCallCapacity`。OneWay 没有业务响应，拒绝记录在接收端。已有调用的响应、取消、流量控制和健康检查不需要额外的业务槽位。

4.1 新增可选的 `UsePeerInboundConcurrency`。设备使用连接池时，单条连接的限制无法约束整个池。下例给每个身份最多 4 个并发入站调用，同时允许最多 128 个身份持有调用槽。

```csharp
listener.UsePeerInboundConcurrency(maxConcurrentCallsPerPeer: 4, maxActivePeers: 128);
dialer.UsePeerInboundConcurrency(maxConcurrentCallsPerPeer: 4, maxActivePeers: 128);
```

- 监听端按正向认证结果处理该监听端的全部入站请求，包括未协商反向调用的连接。拨号端按 `UsePeerAuthenticator` 的反向认证结果合并同一客户端实例内的连接。两个方向各自计数。
- 只有认证结果中非空白的 `Subject` 和完全匹配的 `TenantId` 才能跨连接合并。两项均区分大小写。声明、请求元数据和对端地址均不参与分组。匿名连接及缺少有效 `Subject` 的连接分别占用一个身份名额。需要限制单一设备开多条连接时，请要求认证并提供稳定、唯一的设备标识。
- 两个参数都必须为正数，`maxActivePeers` 默认 1024。已有身份达到调用上限时返回 `ResourceExhausted`，详情为 `AdmissionConcurrency`。身份名额用尽时，新身份收到 `AdmissionPartitionCapacity`。最后一个调用归还槽位时立即释放身份名额。
- 这项限制与连接、服务端和常规准入限制同时生效。请求通过常规准入后才会申请调用槽，聚合上限本身不排队。重入链上的每个入站调用都需要独立的槽。超过限额的子调用会被拒绝，已在途调用的响应仍能交付。

拨号端用 `UsePeerAdmissionControl` 配置反向服务的[准入规则](admission-control.md)，每条连接分别创建控制器。并发规则默认不排队，超额时返回 `ResourceExhausted`，详情为 `AdmissionConcurrency`。开启排队时请设置有限的 `MaxQueueDelay`，同时为重入链设置截止时间。

双方协商启用 Peer RPC 后，两个方向的请求都在通过准入检查后交给线程池执行。即使服务工厂、调用拦截器或处理器在入口处同步等待对端返回，读循环也能继续接收嵌套请求和响应。这同样适用于流式调用和 OneWay。建议优先使用 `await`，减少等待时占用的工作线程。只在一端开启 Peer RPC 时，普通调用沿用原来的执行路径。

接收端会在调度前保留调用参数，参数副本占用该端的 `MaxDecodedBytesInFlightPerServer` 预算。已解压的请求复用原有缓冲区和预算。预算不足时，需要响应的调用会收到带 `ServerDecodedBytes` 详情的 `ResourceExhausted`。运行时在处理结束后归还容量，调用方取消等待时，仍在执行的处理器会继续占用容量。

反向接收缓冲有独立的容量限制。触及暂停阈值的完整帧仍会交给反向接收端，正向响应和流控帧可以继续通过。如果反向缓冲尚未恢复就又收到完整反向帧，运行时会关闭共享连接。发送大参数时，应限制并发反调数，并结合[容量选项](limits-and-tuning.md)评估突发流量。

## 发送优先级与队列容量

两个方向共用一个物理写入者。反向发送分别为控制帧、Unary 回包、请求与流数据保留三个转发位置，每个位置最多有一个帧等待物理队列接纳或刷出。普通配额用尽时，控制帧和回包仍能使用各自的预留容量。取消可以越过无关请求，但要等本次请求和此前的窗口更新。流数据与流结束帧按顺序发送。排空会等待已提交的物理写入完成。

回包与普通请求或流数据同时等待时，物理写入者每连续取出 8 个回包就给其他队列一次发送机会。反向请求在等候入队时，已有回包占用的预留字节不会重复扣减普通容量。有必要时，新的异步回包也会等待。控制帧仍保有独立的预留容量。

同一发送队列中，已入队的流数据和结束帧都有轮到发送的机会，即使窗口更新和新请求持续到来。刷新仍会等待此前的工作写完，包括为保证顺序而暂存的取消帧。反向队列选出帧后还要申请物理队列的容量，这一步仍可能等待。

Peer 端点的 [`MaxSendQueueBytes`](limits-and-tuning.md) 小于 32 KiB 时，两份预留各为总上限的四分之一（向下取整，最多 4 KiB）。小队列为空时仍可单独接纳一个超限帧。预留放不下整帧、单个大帧占满队列或底层写入本身停滞时，其他帧仍需等待。持续同步写入回包时，如果等待中的反向请求无法与这些回包同时放入队列，也无法保证等待时长。应给预期的请求、回包和控制帧留足空间。

短暂拥塞时，消费端可继续返回已读数据，运行时会等待发送额度来发布窗口更新。后续取消要等此前的窗口更新入队。正向和反向会话各自受[窗口更新的等待上限](limits-and-tuning.md)约束，任一方向超限或超时都可能关闭共享连接。

## 区分调用角色和建连角色

调用指标的 `rpc.side` 仍按本次 RPC 标记发起方和处理方。配置 Peer 的端点在完整采样的调用 Activity 上同时记录 `rpc.side` 和 `rpc.sharplink.transport_role`。后者只取 `dialer` 和 `listener`，不包含设备身份或会话编号。发起反向调用时，监听端是 RPC 客户端。

| 方向 | 发起方的两个标签 | 处理方的两个标签 |
| --- | --- | --- |
| 设备 → 中心 | `client`、`dialer` | `server`、`listener` |
| 中心 → 设备 | `client`、`listener` | `server`、`dialer` |

## 排空与迁移

需要保留响应时，先停止发起新请求，再按下表选择关闭方式。排空中的会话不会再被活跃会话查询选中。已经开始的流不会迁移到另一条连接。

从 4.1 起，`SharpLink.Server` 包为内置客户端和监听端会话提供两个 `StopPeerGracefullyAsync` 扩展方法。按需要关闭的范围选择其中一个。

拨号端要停止整个客户端时，使用 `SharpLink.Client` 命名空间下的扩展方法。固定连接池、静态集群和动态集群的所有连接共用同一个宽限期。停止后客户端不会重连。如果连接没有协商 Peer RPC，只等待拨号端发出的在途调用。

```csharp
await client.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct);
```

监听端要关闭一条物理连接时，使用 `SharpLink.Server` 命名空间下的扩展方法。通过会话 ID 指定连接，同身份的其他连接和监听器可以继续工作。拨号端仍可按重连策略重新接入。

```csharp
if (server.Peers.TryGetSessionById(sessionId, out var peer))
    await peer!.StopPeerGracefullyAsync(TimeSpan.FromSeconds(10), ct);
```

两种操作都会停止接收新请求，给已准入的调用和流留下完成时间。排空期间，已准入的请求仍可创建或复用连接级服务。监听端收到反向 GoAway 后，会话立即进入 `Draining`。注册表和端点不再选择该会话，端点的新调用仍可使用同身份的其他合格连接。已缓存的会话代理拒绝新调用。如果反向握手还在补充绑定，监听端不会发布该会话，已准入的正向调用仍可在宽限期内完成。监听端等已进入的正向 OneWay 处理器结束后再回复 GoAway。每次 OneWay 调用仍只表示本地发送完成，应用需要逐条确认时请使用有响应的方法。

如果拨号端在反向契约补绑期间发起停机，监听端会确认停机请求，保留已准入的正向调用，并跳过新会话通知。此时反向客户端可能尚未开始发送心跳。反向服务排空期间由物理连接的心跳和停机宽限期控制连接寿命。

宽限期可设为零，表示立即断开。到期后会强制断开，剩余调用可能失败，清理资源还需要额外时间。拨号端首次调用 `StopAsync` 或 `StopPeerGracefullyAsync` 决定停机方式。监听端同一会话的首次 `StopPeerGracefullyAsync` 决定其宽限期。重复调用不会重新计时。启动后，取消 `ct` 只结束本次等待。传入已取消的令牌时，监听端不会启动新的会话排空，拨号端仍会启动客户端停机。

| 操作 | 对在途调用的影响 |
| --- | --- |
| 监听端调用 `await server.StopAsync(TimeSpan.FromSeconds(5), ct)` | 两个方向已接收的工作共用传入的宽限期。协商了 Peer RPC 的监听端发出 GoAway 后，会在剩余时间内等待拨号端结束物理连接，让设备有时间处理已收到的反向 OneWay。超时后仍在处理的调用可能被取消或失去响应。`ct` 只取消本次等待。 |
| 监听端调用 `await peer.InitiateGoAwayAsync(cancellationToken: ct)` | 停止本连接接收新调用，等待反向在途请求、发送队列和已进入的正向 OneWay 处理器，再发送 GoAway。方法返回时有响应的正向调用可能仍在收尾。拨号端可能重连。 |
| 拨号端缩小固定连接池，或对固定、静态、动态拓扑进行滚动刷新 | 旧连接退出正向选路，等正向在途工作结束，再给反向排空最多 **5 秒**。这段时间包括尚未完成的反向握手、反向服务收尾、发送队列刷新和对端 GoAway 确认。超时后释放旧连接，剩余响应可能丢失。 |
| `peer.DisposeAsync()` 或 `client.StopAsync()` | 前者断开这条物理连接，后者停止客户端及重连。两者都可能使在途调用失败。 |

一次会话的多个 `InitiateGoAwayAsync` 调用共用同一排空过程。提交前令牌已取消时不会启动排空。提交后取消令牌只结束该调用方的等待，不能重新打开准入。要强制结束这条连接可调用 `peer.DisposeAsync()`。手动调用 `InitiateGoAwayAsync` 本身没有固定的 5 秒超时。

监听端先发起排空时，拨号端收到 GoAway 后等待已接收的反向调用结束，沿用监听端的停机期限。GoAway 帧不携带时长，监听端通过到期断开连接来执行期限。拨号端先因拓扑变化退役时，收到 GoAway 确认仍保留原有的 5 秒上限。两种情况下，拨号端都可以调用 `StopAsync` 立即停止，或调用 `StopPeerGracefullyAsync` 设置自己的期限。双方都显式发起优雅停机时，先到期的一方可以强制断开。

从 3.x 迁移时，先将通信双方升级到使用 [Protocol v3](protocol-v3.md) 的 4.1，并重新生成契约代码。协议不自动回退到 v2。普通代理首次调用可自动绑定，`RegisterContract<T>()` 和 `RequireContract<T>()` 控制拨号端希望调用的契约，服务暴露仍需分别配置。已有双工流可以继续使用。若要把原先手工复用在流里的回调改为独立 RPC，需要为回调定义契约并注册反向服务。有关连接替换和绑定时机，见[服务发现与韧性](resilience.md)。
