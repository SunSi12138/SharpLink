# RFC-525　QUIC 传输产品化

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-524](./RFC-524-transport.md) · [RFC-506](./RFC-506-peer-session.md) · [RFC-511](./RFC-511-send-scheduler.md)

从现有实验提取可发布的单流会话，单独评估四流映射。

## 产品路径与实验路径

仓库已经有独立 System.Net.Quic 实验和弱网脚本。建议 5.0 发布可选包 `SharpLink.Transport.Quic`，先支持“一条 QUIC 双向流承载一条完整 PeerSession”。同一父连接允许多个会话，各自独立握手、路由、信用及排空。单个 RPC 仍用会话内原生帧。TCP 用户不应获得 QUIC 平台依赖。

| 映射 | 拟议地位 | 理由 |
|---|---|---|
| 多会话共享一条父连接 | 默认 | 减少重复建连，接受共享拥塞及故障范围 |
| 多父连接池 | 显式配置 | 以更多连接预算换取故障隔离 |
| 每会话四条优先级流 | 独立实验 | 现有全局提交序号仍会产生跨流等待 |
| 每 RPC 一条流 | 不纳入本轮 | 会改变绑定、调度和关闭的成本模型 |

## 最小接口与生命周期

```csharp
builder.ListenQuic("quic-in", endpoint, certificate, options);
builder.DialQuic("quic-out", address, serverName, options);
```

正式模式提议独立 ALPN `sharplink-v4`。不接受实验标识，不尝试其他线格式。使用平台证书与主机名验证，应用身份仍按 [RFC-513](./RFC-513-identity.md) 检查。证书和外部 factory 的所有权写入配置。平台不支持时明确返回 Unsupported，不无声改用 TCP。首版不发送早期业务数据。

每个父连接槽按已交付及正在打开的会话数选择。拨号期限覆盖排队、握手、开流和会话准备，限制物理连接、每连接并行流及待交付载体三种容量。先复用实验初值进行压测，再冻结默认值。上限耗尽时有界等待，停止唤醒所有未交付请求。已交付流持有独立父租约。单流失败仅终止对应会话；父连接故障一次性通知全部子会话，新拨号可填补空槽，已有请求不得重放。

## 四流方案的取舍

实验按优先级映射双向流 0、4、8、12，全局序号保证 Cancel 和 End 不越序，但早期大批次丢包时后续流也可能等待。保留专用实验 ALPN。只有独立验证无乱序、内存有界，并在预先声明的弱网工作负载下反复降低短调用 P99，才另行提议启用。默认包不暴露四流开关。

## 验收与发布

1. 基于现有 smoke 和 lanes-smoke 复用真实 UDP 测试，增加双向回调、单流重置而兄弟流继续、父连接退出、开流取消、停机竞态、平台不支持、错误 ALPN 与主机名。Windows/Linux 和 .NET 10/11 各记录结果。
2. 在独立进程比较相同载荷、并发和会话数的 TCP/TLS、共享父连接及独占父连接。分开测量无损回环与双向延迟、丢包条件。分别报告握手、首调、稳态、队列延迟、CPU、RSS、错误率及 P99。
3. 进入正式包清单前提供实际 nupkg 消费、安装说明、已验证平台与运行时依赖清单。未通过的平台不作支持承诺。没有证明四流收益不阻塞单流模式的独立发布。

## 4.1 设计依据

- [experiments/SharpLink.Transport.Quic/README.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/experiments/SharpLink.Transport.Quic/README.md)
- [experiments/SharpLink.Transport.Quic.Tests/README.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/experiments/SharpLink.Transport.Quic.Tests/README.md)
- [experiments/SharpLink.Transport.Quic/QuicClientTransportFactory.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/experiments/SharpLink.Transport.Quic/QuicClientTransportFactory.cs)
