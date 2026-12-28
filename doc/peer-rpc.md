# 在同一条连接上双向调用

设备可以主动连接中心，再让中心通过这条连接调用设备上的服务。设备无需开放监听端口。SharpLink 4.0 的 Peer RPC 保留两种建连角色，拨号端负责外连和重连，监听端负责接入和选择对端。连接建立后，两个方向可独立发起调用，每个方向都有自己的服务契约、授权和超时。两者共用同一条物理连接。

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

拨号端用 `SharpLinkClientBuilder.AddService<ISensor>(sensor)` 注册反向服务。监听端用 `SharpLinkServerBuilder.AddService<IHub>(hub)` 注册正向服务，再调用 `EnablePeerRpc()` 或 `OnPeerConnected(...)`。监听端配置 `UsePeerAuthenticator(...)` 也会启用 Peer 协商。只在监听端调用 `AddService` 不会开启反向调用。

双方都启用后，[Protocol v3](protocol-v3.md) 才会协商反向调用能力。拨号端至少要注册一个反向服务，单独配置验证器或拦截器不会发起协商。只有一端启用时，仍可使用正向 RPC。监听端没有启用 Peer 时，访问 `server.Peers` 会抛出 `NotSupportedException`。

同一客户端或服务端实例内的连接和服务共用该实例的运行时上下文。Peer 两个方向共用物理连接和最终发送队列。反向端点按连接创建独立的运行时上下文，沿用本端的 `TimeProvider` 和流控设置。一个方向的路由授权不能在另一个方向上使用。

传给 `AddService(instance)` 的服务对象归应用所有。同一对象可能同时处理多条连接的回调。请确保它能并发使用，并在相关客户端停止、回调结束后再释放它。

**先确认服务暴露范围。** 监听端使用 `AddService` 或启用 Peer 会关闭自动服务注册。以前依赖自动发现的服务需要逐个调用 `EnableService<T>()`、`ReplaceService<T>(...)` 或 `AddService<T>(...)`。拨号端只暴露显式添加的实例。传入的实例由应用管理，多个并发调用可能共享同一实例。

## 等待反向服务就绪

`client.ConnectAsync` 成功时，反向握手可能仍在进行。需要立即反调时，在监听端启动前注册 `OnPeerConnected`，并像示例一样用有超时的等待取得会话。反向握手失败会断开这条物理连接。若业务必须依赖双向能力，应把收到可用的 Peer 会话纳入业务就绪条件。

- 监听端在反向握手成功后登记会话，再异步执行通知。连接池会产生多次通知。连接在通知执行前已关闭或开始排空时，通知可能被跳过。
- 连接有效时，回调中未处理的异常会导致连接断开。断连后框架不等待回调完成。请自行管理回调启动的后台任务，避免长期持有旧会话。
- 反向握手沿用本端的 `HandshakeTimeout`（默认 10 秒）和 `MaxHandshakeBindEntries`（默认 256），帧长受物理连接协商结果限制。握手可携带的契约和方法数有限。反向服务摘要只占用正向绑定之后剩余的条目和字节空间，摘要缺少某契约不能据此判定该服务不可用。调用仍需以反向连接上的实际绑定结果为准。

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

## 元数据、取消与流

正向调用可通过 `client.CreateProxy<T>(new RpcProxyOptions { Metadata = metadata }).Service` 发送请求元数据。处理器从 `call.Metadata` 读取。监听端的 `peer.GetProxy<T>()` 当前没有选项参数，需要传给反向服务的业务字段应写进契约。正向请求的元数据和身份不会随反调自动复制。

处理器可以在返回单次响应前调用一次 `call.SetResponseHeaders(...)`，或在结束输出流前调用一次 `call.SetResponseTrailers(...)`。普通客户端可通过调用拦截器中的 `next.Observe()` 读取响应头或流结束后的尾部元数据。反向代理没有公开的调用方观察器配置入口。拨号端的 `AddPeerInterceptor` 配置的是反向服务的接收管道。

示例把正向调用的 `CancellationToken` 和 `call.ParentDeadline` 分别传给反向方法。前者传播取消，后者限制子调用的剩余时间。只传截止时间不会传递取消令牌。反向代理的单次请求响应调用（Unary）默认超时为 30 秒。方法上指定的超时会替代默认值，可以长于 30 秒。流式调用和 OneWay 默认不套用这个时长，需用方法超时、父调用截止时间或取消令牌限制等待。传入父调用截止时间后，子调用还受父调用剩余时间限制。

反向调用支持单次响应、OneWay、输入流、输出流、双工流和多个具名输入流。用 `await foreach` 消费输出流，手动取得枚举器时应在提前退出时释放它。长时间运行的服务需要主动观察取消令牌。OneWay 没有业务完成确认。可在拨号端通过 `UsePeerAdmissionControl` 限制每条连接上的反向入站调用。双向调用仍然共享物理带宽和连接故障，避免让两个处理器持有同一把业务锁互相等待。

反向 Unary 通过准入检查后，会先保留调用参数，再由工作线程执行处理器。参数副本占用拨号端的 `MaxDecodedBytesInFlightPerServer` 预算。预算不足时，调用方收到带 `ServerDecodedBytes` 详情的 `ResourceExhausted`。处理器完成、取消或抛错后，运行时归还这部分容量。

反向接收缓冲有独立的容量限制。触及暂停阈值的完整帧仍会交给反向接收端，正向响应和流控帧可以继续通过。如果反向缓冲尚未恢复就又收到完整反向帧，运行时会关闭共享连接。发送大参数时，应限制并发反调数，并结合[容量选项](limits-and-tuning.md)评估突发流量。

## 排空与迁移

需要保留响应时，先停止发起新请求，再按下表选择关闭方式。排空中的会话不会再被活跃会话查询选中。已经开始的流不会迁移到另一条连接。

| 操作 | 对在途调用的影响 |
| --- | --- |
| 监听端调用 `await server.StopAsync(TimeSpan.FromSeconds(5), ct)` | 两个方向已接收的工作共用传入的宽限期。超时后仍在处理的调用可能被取消或失去响应。`ct` 只取消本次等待。 |
| 监听端调用 `await peer.InitiateGoAwayAsync(cancellationToken: ct)` | 停止本连接接收新调用，等待反向在途请求和发送队列，再发送 GoAway。方法返回时正向工作可能仍在收尾。拨号端可能重连。 |
| 拨号端缩小固定连接池，或对固定、静态、动态拓扑进行滚动刷新 | 旧连接退出正向选路，等正向在途工作结束，再给反向排空最多 **5 秒**。这段时间包括尚未完成的反向握手、反向服务收尾、发送队列刷新和对端 GoAway 确认。超时后释放旧连接，剩余响应可能丢失。 |
| `peer.DisposeAsync()` 或 `client.StopAsync()` | 前者断开这条物理连接，后者停止客户端及重连。两者都可能使在途调用失败。 |

一次会话的多个 `InitiateGoAwayAsync` 调用共用同一排空过程。提交前令牌已取消时不会启动排空。提交后取消令牌只结束该调用方的等待，不能重新打开准入。要强制结束这条连接可调用 `peer.DisposeAsync()`。拨号端计划退役使用的 5 秒上限不适用于手动发起的 GoAway。

从 3.x 迁移时，先将通信双方升级到使用 [Protocol v3](protocol-v3.md) 的 4.0，并重新生成契约代码。协议不自动回退到 v2。普通代理首次调用可自动绑定，`RegisterContract<T>()` 和 `RequireContract<T>()` 控制拨号端希望调用的契约，服务暴露仍需分别配置。已有双工流可以继续使用。若要把原先手工复用在流里的回调改为独立 RPC，需要为回调定义契约并注册反向服务。有关连接替换和绑定时机，见[服务发现与韧性](resilience.md)。
