# RFC-002　同一物理连接上的 Peer RPC

SharpLink 4.0 已采用可选的双向 RPC。帧格式、方法路由和发送优先级沿用 [RFC-001](./RFC-001-protocol-v3-and-auto-binding.md)。

## 1. 设计动机与范围

设备代理或工作节点通常只能主动连向中心。中心需要在该连接上调用指定节点的服务，同时处理来自节点的普通请求。让应用自行在双工流上实现回调，会重复处理寻址、超时、取消、错误和流控。

4.0 保留拨号端和监听端的配置边界。拨号端负责建连和重连，监听端负责接入和选择已连接的对端。双方协商成功后，同一条物理连接可分别承载正向与反向 RPC。

## 2. 已采用的配置与寻址

拨号端通过 `SharpLink.Server` 包提供的客户端 Builder 扩展注册回调服务。监听端启用 Peer 能力，显式列出允许调用的服务。以下片段假设已配置传输、正向认证和超时策略。

```csharp
dialer.AddService<IWorkerControl>(worker)
    .UsePeerAuthenticator(verifyListener);

listener.EnablePeerRpc()
    .AddService<IJobService>(jobs)
    .UsePeerAuthenticator(listenerCredentials)
    .OnPeerConnected(peer =>
    {
        Console.WriteLine(peer.SessionId);
        return ValueTask.CompletedTask;
    });
```

监听端启用 Peer 或使用 `AddService` 会关闭自动服务注册。调用方负责释放传入的服务实例。拨号端可通过 `UsePeerAdmissionControl` 和 `AddPeerInterceptor` 为反向调用单独设置准入与拦截器。

反向客户端连接完成并确认物理会话仍然可用后，监听端将 `IPeerSession` 登记到 `server.Peers`，随后调用 `OnPeerConnected`。正向连接就绪与反向代理可用有先后顺序。示例中的通知同步完成。异步通知应返回代表整个操作的 `ValueTask`，连接有效时未处理的通知异常会导致断连。

| 选择条件 | 注册表操作 | 范围 |
|---|---|---|
| 已知物理会话 | `TryGetSessionById(sessionId, out var peer)` | 只返回指定的活跃会话 |
| 已认证的对端身份 | `TryGetSession(peerId, out var peer)` | 在同一身份的活跃会话中轮询 |

`PeerId` 来自正向认证上下文的主体。没有主体的会话不能按身份查找。需要回到原连接时使用 `SessionId`。查找和发起 RPC 之间仍可能发生断连或身份过期，调用方应处理失败。断线后重新查找会话并获取代理。

```csharp
if (server.Peers.TryGetSessionById(sessionId, out var peer) && peer is not null)
{
    var control = peer.GetProxy<IWorkerControl>();
    await control.RunTaskAsync(command, ct);
}
```

## 3. 方向与会话隔离

双方协商 `PeerBidirectionalRpc` 后，物理会话在完成正向握手和初始清单交换后打开 `ReversePeerTransport`。监听端通过这条逻辑传输建立反向客户端，拨号端承载反向服务。两个方向分别完成认证与契约绑定。反向会话不能继续嵌套创建 Peer 通道。

| 消息 | 方向判定 |
|---|---|
| 新请求及带输入流的单向请求 | 拨号方发起的调用使用奇数 ID，监听方使用偶数 ID，零无效 |
| 响应、取消、流数据、流完成和窗口更新 | 沿用原调用的 ID，按奇偶性送至对应逻辑会话 |
| 不以调用 ID 区分方向的控制帧 | 使用专门的反向控制操作码。绑定事务保留自己的序号空间 |

物理读循环是底层输入的唯一读取者。它校验方向并把完整的反向帧转交给有界接收管道。反向写入以完整帧提交给物理发送泵，复用容量和刷新控制。两个方向分别维护待完成调用与绑定状态，不能跨方向重用路由或凭据。

## 4. 反压、重入与关闭

- 发送端为控制消息和响应预留字节预算。取消使用控制预算，同时遵守对应请求的顺序。`StreamData` 与同流 `StreamComplete` 保持 FIFO，避免接收方先看到流结束。
- 新请求的业务准入与响应完成分别处理。窗口更新允许写入方在恢复信用后继续发送。两个方向仍共享物理连接的带宽和故障边界。
- 回调可能重入原服务。应用应避免持有对端回调所需的锁，为嵌套调用设置期限。需要沿用父调用的剩余时间时显式传入 `SharpLinkCallContextValue.ParentDeadline`，取消和授权分别处理。
- 监听端调用 `IPeerSession.InitiateGoAwayAsync` 时，先标记排空并等待反向调用，再发送带最后接收请求 ID 的正向 GoAway。这样可以降低拨号端提前关闭空闲连接、截断反向响应的风险。取消、超时及物理断连仍可能中止调用。会话结束时从注册表移除。

## 5. 未采用的方案与验收标准

4.0 未采用合并两端 Builder、无条件开放反向服务或自动继承另一方向的授权。业务级循环依赖检测、跨节点任务编排和断线后自动迁移既有代理均不属于本设计。

1. 单向端点不得接受未经协商的反向请求。验证方向错误、反向认证失败、身份过期和未暴露契约的处理。
2. 双向同时调用时覆盖 Unary、OneWay、输入流、输出流及双工流。校验取消、超时和响应只影响对应方向与调用。
3. 多身份、多连接场景下核对精确寻址、同身份轮询和断连清理。对端重新接入后，旧代理不得发往新的物理连接。
4. 在小发送预算、低准入并发和大流并存时验证响应与窗口更新能推进，流尾不越过数据。覆盖在途反调期间排空、并发停止与异常断开，检查挂起调用和缓冲区是否释放。
5. 单独测量普通单向连接和启用 Peer 的连接在相同负载下的分配、吞吐与尾延迟。
