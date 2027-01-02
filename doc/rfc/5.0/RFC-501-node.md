# RFC-501　Node 与统一启动模型

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-502](./RFC-502-runtime-context.md) · [RFC-503](./RFC-503-service-registration.md)

把监听、拨号和本地服务放到同一节点，明确启动、就绪、停止各自的承诺。

## 为什么把节点作为应用入口

4.1 允许 Builder 共享上下文，但一个工作进程要接收本地请求、向中心报到并接受反调，仍需安排两个端点的启动和停止。5.0 让 `SharpLinkNode` 持有端点、发布目录和对端索引。Dialer 与 Listener 只决定谁建连。每一笔请求独立决定调用方与处理方。只发请求的工具不创建监听器、入站服务容器或反向会话。

## 用户路径

以下是拟议签名。`Expose.On` 按本地端点名限定发布范围。`master` 是出站连接配置名，`loopback` 是监听入口。示例假定两者已配置所需的身份和传输策略。

```csharp
await using var node = SharpLinkNode.CreateBuilder()
    .ListenTcp("loopback", IPAddress.Loopback, 5000)
    .DialTcp("master", host, port)
    .Build();

await using var worker = await node.CreateServiceAsync<IWorker>(
    instance, expose: Expose.On("master"), cancellationToken: ct);
await node.StartAsync(ct);
var peer = await node.ConnectAsync("master", ct);
var hub = peer.CreateProxy<IHub>();
await hub.PrepareAsync(TimeSpan.FromSeconds(3), ct);
await hub.Service.ReportAsync(report, ct);
await node.StopAsync(TimeSpan.FromSeconds(10), ct);
```

此处本机端口不能访问 `IWorker`。只有明确选择 `master` 且对端获得对应授权才可反调。没有监听端口的节点同样可以提供这个服务。业务服务在 Build 之后使用，Builder 冻结基础配置，不保存另一份服务表。

## 生命周期与竞争

| 操作 | 对外承诺 | 并发及失败 |
|---|---|---|
| Build | 校验重名、引用与预算，取得上下文租约 | 不绑定端口。失败归还已取得资源 |
| StartAsync | 所有必需监听器就绪、本地目录可见、监督任务已启动 | 共享一次启动。先准备全部入口，最后允许分派。任一必需入口失败则回收资源并进入 Faulted |
| ConnectAsync | 返回一个满足目标必需方向与契约的活跃会话 | 启动前拒绝。并发等待复用拨号任务，各自取消等待。连接池寻址见 [RFC-508](./RFC-508-proxy.md) |
| StopAsync | 关闭新工作入口，按共同截止时间排空 | 首个停止者决定宽限期。停止抢先时禁止再发布 Running，后续取消只停止对应等待 |
| DisposeAsync | 触发尚未开始的停止并归还所拥有的资源 | 重复调用共享清理结果，外借上下文不随节点关闭，随后释放服务句柄复用原排空结果 |

启动不等待全部远端，以免互连节点都在等对方启动。`Created → Starting → Running → Draining → Stopped` 为正常路径。停止允许从 Created 直接结束。Faulted 记录原始原因并参加同一清理流程。停止后的节点不可重启。应用要求某个远端就绪时显式等待目标，独立于本地存活。

## 验收

1. 两节点同时启动、相互拨号，各自从同一会话调用对方。无网络的纯监听节点不启动拨号监督器。
2. 第二个监听器绑定失败，第一个端口可立即重用，没有服务被调用。Build 后未启动就释放也归还上下文租约。
3. 在每个启动阶段插入 Stop 和并发服务变更。最终要么发布并参加排空，要么明确拒绝。所有等待方都能结束。

## 4.1 设计依据

- [doc/shared-runtime-context.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/shared-runtime-context.md)
- [doc/hosting-and-services.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/hosting-and-services.md)
- [src/SharpLink.Abstractions/ISharpLinkClient.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/ISharpLinkClient.cs)
- [src/SharpLink.Abstractions/ISharpLinkServer.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/ISharpLinkServer.cs)
