# RFC-526　遥测、健康与诊断

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-509](./RFC-509-calls.md) · [RFC-515](./RFC-515-topology.md)

从进程角色切换到本次调用方向，统一就绪、错误和延迟归属。

## 观测一次调用时先确定方向

4.1 按 SharpLink.Client 和 SharpLink.Server 发布调用活动。5.0 同一节点可能在一条入站调用内再发起反调。建议使用统一 `SharpLink` Meter 与 ActivitySource，用 `rpc.direction=inbound|outbound` 表示本次调用，用 `transport.role=dialer|listener` 表示建连角色。两者相互独立。

| 信号 | 增量时点 | 验证 |
|---|---|---|
| `rpc.calls` | 本地逻辑终态一次 | 一次重试仍计一次出站调用 |
| `rpc.attempts` | 物理尝试定案一次 | 未发送和已提交分列 |
| `rpc.duration` | 从逻辑开始至用户可见终态 | 流读到终态或放弃，不能在返回枚举器时结束 |
| `rpc.queue.duration` | 入队至选中、超时或拒绝 | 按入站准入与出站发送分组 |
| `rpc.active.leases` | 获得与最后归还 | 已取消但处理器仍运行时保持正值 |
| `rpc.retirement.duration` | 发布至旧资源实际归还 | 单独记录超过宽限期的事件 |

默认维度限制为方向、传输类别、调用形态、结果类别与固定阶段。PeerId、SessionId、完整地址、用户参数和任意方法名不作为默认标签。采样跟踪按需记录受控的本地操作标识，把子调用链接到父调用，重试为独立子活动。无监听器时禁止预先构造标签集合、字符串或异常描述。

## 健康判断

Node 存活只检查自身调度和致命故障。本地可服务性检查必需入口是否开放及所需服务是否已发布。远端就绪按目标组核对就绪端点和必需授权。业务健康探针另行调用，设独立期限，不计入灰度样本。外部健康检查按配置组合这些信号，报告阻塞阶段。

## 验收

构造一笔 A 到 B 的调用，B 回调 A 一次。两端总共应有两个出站、两个入站逻辑记录。再给外层请求插入一次未发出的失败尝试，入站数不变。用数万个身份更替测试维度上限。分别在关闭、仅 Meter、详细采样下测吞吐与分配；校验停止后无仍引用可回收模块的观测回调。

## 4.1 设计依据

- [doc/observability.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/observability.md)
- [doc/observability-contract-ledger.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/observability-contract-ledger.md)
- [doc/health-probe-contract.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/health-probe-contract.md)
- [src/SharpLink.Client/SharpLinkClient.CallControlTelemetry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Client/SharpLinkClient.CallControlTelemetry.cs)
