# RFC-514　接入、准入与资源预算

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-509](./RFC-509-calls.md) · [RFC-513](./RFC-513-identity.md)

将多端点和网关的业务并发归入同一预算，保留传输与方向配额。

## 谁在占用资源

当原生 RPC 和 JSON-RPC 指向同一个服务时，分别计算并发会让配置为 8 的数据库服务实际进入 16 个请求。5.0 默认按 Node 上的服务身份共享业务预算。接入开销、网络字节和业务执行分开计量。

| 层次 | 申请时点 | 释放时点 |
|---|---|---|
| 物理连接和握手 | 接入或开始握手 | 连接清理完成、握手定案分别归还 |
| 传输会话与方向 | 交付载体、启用方向 | 对应会话或方向结束 |
| Node / 契约 / 方法 / 身份 | 调用通过授权后 | 业务及实际资源清理结束 |
| 活动流、缓存字节与解码 | 建立或预留 | 所有权交接或释放 |

同一调用进入网关后直接执行本地业务只取得一次业务许可，用进程内不可伪造的租约对象标识。跨进程转发时上游独立准入。身份额度按租户、主体与契约聚合，增加连接数不能放大同一身份的额度。A/B 灰度默认共用契约上限。

## 申请、排队与更新

按 Node、契约、方法、身份固定次序检查。不能满足时回滚本次预留，在有界等待队列登记一次。唤醒后重新验证，只有提交准入时消费速率额度。业务拒绝不得堵住会话 Reader。OneWay 默认不排队，拒绝记丢弃计数。排队取消、超时、唤醒和策略变更竞争时只有一个完成者。

收紧容量时，沿用老计数。例如 8 个活跃调用期间上限从 8 调至 3，不驱逐原调用；降到 2 个时才允许再进 1 个。分区键表有硬上限，只回收无活跃、无排队、无待返还的项。不能把新策略发布当作清空现有资源占用的办法。

## 验收

原生 6 路、网关 6 路争用上限 8，峰值业务并发必须不超过 8。另测多会话回调、排队时凭据到期、关闭时等待者清理、延迟返回的处理器、无读者的流。拒绝原因要能区分握手、方法、分区与队列，使用聚合指标观察容量恢复。

## 4.1 设计依据

- [doc/admission-control.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/admission-control.md)
- [src/SharpLink.Server/Admission/SharpLinkAdmissionController.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Server/Admission/SharpLinkAdmissionController.cs)
- [test/SharpLink.IntegrationTests/JsonRpcGatewayTests.SharedAdmission.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/JsonRpcGatewayTests.SharedAdmission.cs)
