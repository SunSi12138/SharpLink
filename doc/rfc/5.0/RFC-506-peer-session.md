# RFC-506　原生双向 PeerSession

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-502](./RFC-502-runtime-context.md) · [RFC-507](./RFC-507-wire.md)

一条有序传输会话只建一套读写循环，独立控制两个调用方向。

## 消除反向端点套用

4.1 在拨号端构造反向 Server，在监听端经 `ReversePeerTransport` 构造反向 Client。5.0 用同一个 `PeerSession` 直接承载两个方向。一个会话绑定一个有序传输载体，TCP 通常是一条连接，QUIC 可以是一条双向流。会话不能递归创建另一对端点。

| 组件 | 数量 | 职责 |
|---|---:|---|
| Reader、SendPump、关闭协调器 | 每会话各 1 | 唯一读入口、统一字节队列、终止和故障广播 |
| 调用发起与响应匹配 | 每个获准出站方向 1 份 | 分配本端请求号，管理待完成项、绑定和重试 |
| 入站分派 | 每个获准入站方向 1 份 | 按授权解析服务、申请租约、执行业务 |
| 方向状态 | 最多 2 份 | 独立凭据、能力、窗口、目录、路由与关闭边界 |

若只发出请求，入站业务分派器和关联表无需实例化；控制与响应处理继续可用。两个方向复用上下文、传输与时间源。任何方向禁止在 Reader 内直接执行用户委托或阻塞等待对端回调。

## 会话发布与停止

`Negotiating → Active → Draining → Closed`。握手时声明所需方向，所有必需方向的认证、授权和必需绑定完成后才登记为 Active。可选方向只会以已协商结果发布，未启用的回调必须返回能力错误。`ConnectAsync` 和 `OnPeerConnected` 观察同一份就绪快照。通知在发布后异步执行，观察器异常进入诊断，不能替代认证决策。

停止先从可选会话集合移除，冻结两个方向的新调用与新授权。每端公布本端已接收请求边界，保留已准入的生产者、读取者、在途回复和必要控制消息。双方发完终态并确认排空后再释放载体。截止时强制结束网络等待，迟到的用户代码继续持有本地资源租约。物理故障让所有受影响方向各自完成一次。新连接使用新 SessionId。

## 验收与反例

- A 调 B，B 在返回前调用 A，A 同时发送大流。把业务并发设为 1，验证控制消息能推进；若业务递归需要一个已占满的许可，应在期限内返回明确拒绝，不能借此绕过配额。
- 大量建立只发请求的会话，断言没有 `ReversePeerTransport`、反向 Builder 或按连接构造的 RuntimeContext。对启用双向的相同负载记录创建次数和常驻内存。
- 两端同时排空、握手后立即停机、回调期间凭据过期。旧代理不可进入新会话，在途工作按同一宽限期结束。

## 4.1 设计依据

- [src/SharpLink.Runtime/PeerRpc/ReversePeerTransport.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/PeerRpc/ReversePeerTransport.cs)
- [src/SharpLink.Server/PeerRpc/SharpLinkServer.Peer.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/PeerRpc/SharpLinkServer.Peer.cs)
- [src/SharpLink.Server/PeerRpc/SharpLinkClientPeerExtensions.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/PeerRpc/SharpLinkClientPeerExtensions.cs)
