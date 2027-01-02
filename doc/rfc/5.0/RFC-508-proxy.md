# RFC-508　Proxy、会话寻址与预绑定

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-506](./RFC-506-peer-session.md)

两端共享 CreateProxy 和 GetProxy，区分固定会话与逻辑目标。

## 同一种调用入口，两种寻址保证

4.1 的 `IPeerEndpoint.GetProxy` 可以按身份轮询，`IPeerSession.GetProxy` 固定会话，而完整的准备句柄主要由 Client 提供。5.0 在两端使用相同的代理工厂。目标决定选路范围，避免把连接池选项传给单一会话。

```csharp
var fixedProxy = session.CreateProxy<ISensor>();
await fixedProxy.PrepareAsync(TimeSpan.FromSeconds(2), ct);
var byId = node.Peers.GetEndpoint("device-01", tenantId: "east");
var reusable = byId.CreateProxy<ISensor>();
var quick = session.GetProxy<ISensor>();
```

`GetProxy<T>()` 等价于默认 `CreateProxy<T>().Service`。创建时只解析本地生成描述，不发起连接，不保证远端可达。`RpcProxy<T>` 保存服务接口、准备策略与本地契约租约。会话丢失和模块退出时必须使旧的通道引用失效。

| 目标 | PrepareAsync 的精确定义 | 下一次调用 |
|---|---|---|
| 固定 Session | 只绑定此会话和方向 | 断连后返回 Unavailable，不移到新连接 |
| 身份 Endpoint | 捕获当前合格会话快照，至少一条准备成功，发布成功子集 | 在仍合格的已准备集合中轮询；不得轮到未准备的连接 |
| 集群目标 | 按 [RFC-515](./RFC-515-topology.md) 选择同一目标版本的候选，满足配置的就绪条件 | 仅在对应集群及契约范围内选择 |

默认首次未准备可按需绑定。`RequireExplicitPreparation` 下已准备集合为空就报 `NotPrepared`。普通模式可重新准备新连接。显式等待重连仅限尚未发送的逻辑目标，计入原预算。已发送工作和流留在原会话。复用前核对租户、身份、授权范围、过期状态和会话代次，不能只比较 PeerId。

## 并发与验收

同一会话上相同方向、版本目标和方法集合的准备请求合并。取消一名等待者不会撤销其他等待者的准备。准备完成后重查代次和活跃性，过期结果不得覆盖新快照。

以同一租户三条会话为例，只有 A 与 C 绑定成功时连续请求只命中 A/C。B 重连后须完成新绑定才能加入。再断掉 A，固定代理失败，逻辑目标继续使用 C。另测同名不同租户、反向回调、原流未结束时轮换连接，以及 100 个同时 Prepare 只有一个相同绑定事务。

## 4.1 设计依据

- [src/SharpLink.Abstractions/RpcProxy.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/RpcProxy.cs)
- [src/SharpLink.Abstractions/IPeerEndpoint.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/IPeerEndpoint.cs)
- [src/SharpLink.Server/PeerRpc/SharpLinkPeerEndpointExtensions.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/PeerRpc/SharpLinkPeerEndpointExtensions.cs)
