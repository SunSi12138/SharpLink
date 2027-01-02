# RFC-509　调用、截止时间、错误与重试

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-506](./RFC-506-peer-session.md) · [RFC-512](./RFC-512-control-plane.md)

一次逻辑调用只有一个截止时间和一个对外终态，物理尝试独立记账。

## 一次调用，多个尝试，一个可见结果

同一条会话上可能同时发生下行命令、回调、超时和重连。以 `LogicalCall` 持有用户可见的截止时间、调用元数据、幂等声明、重试上限和终态。每次 `Attempt` 各自捕获目标、代次、请求号、队列占用和结果。绑定、准入、排队和退避都消耗同一单调时间预算。接收方接收剩余时长，不比较两台机器的时钟。

`Created → Preparing → Queued → Sent → Completed` 仅描述进度。首次终态竞争成功的响应、取消、过期或断连决定用户结果。迟到的完成必须清理租约，不能第二次完成任务。业务已结束和物理读写已释放分开计数。

| 情况 | 调用方看到什么 | 能否再次发送 |
|---|---|---|
| 自动绑定时没有可用目标 | Unavailable，或显式等待重连 | 还没有发出业务请求，可在预算内重新选择 |
| 写入状态无法确认 | Unavailable，附结果未知标志 | 仅明确声明幂等且启用重试的 Unary 可重试 |
| 服务明确拒绝准入 | ResourceExhausted，附作用域与原因 | 仅合格的幂等 Unary 按策略及剩余时间退避 |
| 收到一项后流失败 | 读者收到前缀与一次流错误 | 不重播、不续传 |
| OneWay 本地提交成功 | 仅本端发送承诺 | 不自动重发，带输入时还要等生产者结束 |

## 预算传递与错误分类

重入调用取父剩余时间、本地上限和调用者显式期限的最小值。跨会话传播要求同一获准的身份范围。不得自动复制凭据或请求头。没有可用预算时不创建下一次尝试。调用方可显式传递取消令牌，取消等待不代表对端业务已撤销。

把 `call.ParentDeadline` 传给子调用时，框架在本进程内核对来源会话。可在同一会话使用，或在主体、租户和权限集合完全相同的已认证会话使用。匿名来源只能沿原会话传递。身份范围不匹配时返回 `AuthorizationDenied`，来源凭据已过期时返回 `AuthenticationExpired`。子调用仍按目标自己的授权规则执行。显式传入 `default` 不附加父期限限制。

所有通道用同一错误分类，包含稳定 Code、Detail、发生阶段、结果是否可知和有限诊断信息。远端应用错误、调用者取消、框架截止时间与传输失败分别归类。不得通过解析日志字符串决定重试。JSON-RPC 对应关系见 [RFC-522](./RFC-522-jsonrpc.md)。

节点调用的详细采样提供 [`rpc.failure` 事件](./RFC-526-telemetry.md#读取一次失败)。例如，收到明确准入拒绝后，重试等待用尽了预算。失败的尝试记录 `Admission` 和拒绝原因，逻辑调用记录 `Backoff` 和 `DeadlineExceeded`。如果首次请求提交后失联，即使替代会话还没准备好，逻辑调用仍保留原来的未知结果。诊断信息不会改变抛出的异常、取消令牌或重试许可。

## 验收

用可控时钟让准备、准入、退避分别消耗 40、30、30 ms，100 ms 截止时必须没有第二个请求。让响应与超时、取消与写完成同拍竞争，用户只收到一次结果，迟到的生产者释放后无残留。重试计数按尝试增加，逻辑调用指标只记一次。验证反向重试不会跳到其他物理会话。

## 4.1 设计依据

- [doc/public-rpc-semantics.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/public-rpc-semantics.md)
- [doc/error-details.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/error-details.md)
- [src/SharpLink.Client/SharpLinkClient.Retry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Client/SharpLinkClient.Retry.cs)
- [test/SharpLink.IntegrationTests/PeerDeadlineTests.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/PeerDeadlineTests.cs)
