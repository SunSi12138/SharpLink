# RFC-505　代次、灰度与协调换代

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-504](./RFC-504-module-catalog.md) · [RFC-508](./RFC-508-proxy.md)

让单服务和整组发布共享选路、回滚、排空与协调规则。

## 替换和灰度各有什么承诺

普通 `ReplaceServiceAsync` 一次提交新主代并停止给旧代发放新执行租约。灰度必须额外保留两份活跃授权，不能通过反复 Replace 模拟。单接口与程序集共享以下过程。程序集是部署单元，契约是选路单元，物理尝试是计量单元。

| 注册状态 | 允许动作 | 成功提交的结果 |
|---|---|---|
| 仅主代 A | Stage(B) | A、B 并存，默认仍选择 A |
| A + B | 调整权重、选择目标代 | 改变新绑定或后续调用的选择 |
| A + B | Promote(B) 或 Discard(B) | 保留一代，另一代停止新准入，返回排空回执 |
| A + B | 普通替换、组内覆盖或再次 Stage | 返回 `RolloutInProgress`，要求先结束灰度 |

`StageServiceAsync` 返回与注册修订绑定的 rollout 句柄。候选包含主代所有服务，逐方法验证输入可接收旧请求、输出可被旧视图读取。非兼容新契约使用新的端点组。灰度未完成时显式移除整个注册需同时撤销两代。并发 Promote 和 Discard 按同一修订竞争。

## 选择何时不可反悔

接收方在分配路由时选择可见代次。调用方可在同一会话取得两个授权，按权重、租户或稳定业务键选择。请求头提交发送队列后禁止改代。已获得服务租约的请求始终执行原实现。若发送与接收之间旧路由被撤销，返回 `RouteRetired`，不得把旧路由号解释为新代，也不隐式重发。服务端落地后仍要等待对端重绑。

健康回滚使用绑定范围的独立样本窗口。以 20 个可计量尝试、25% 阈值为例，第 20 个完成时累计 5 次失败即停止后续候选选路。终态错误和过期计失败，放弃枚举、局部取消、未发出、纯通知和链路中断不计。流按最终结果计一次。旧窗口的迟到结果不能污染重置后的计数。局部回滚不代表全网已撤销候选。

## 两端同时换代

对已参加协调的会话交换 `OperationId、PublisherEpoch、RegistrationId、Revision` 和目标清单，双方分别按本地策略批准。冻结受影响的新绑定，保留控制消息和旧流的推进。各自提交后重新绑定，均确认目标可用才恢复该会话的业务。断开后以最新库存核对双方进度，禁止用通知的到达顺序推断跨节点原子性。未协商协调能力的连接只走普通替换或重连。

## 验收

覆盖两个方向兼容性不对称、候选首项成功后流失败、A/B 同时存在时的零权重、提交前断连、单端已提交对端超时、旧授权排空和程序集回收。每次记录本地已发布、远端已恢复和旧代已释放三个独立结果。

## 4.1 设计依据

- [doc/generation-lifecycle.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/generation-lifecycle.md)
- [doc/coordinated-version-change.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/coordinated-version-change.md)
- [src/SharpLink.Abstractions/SharpLinkHealthGenerationRouter.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Abstractions/SharpLinkHealthGenerationRouter.cs)
- [test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.CanaryStreamHealth.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.CanaryStreamHealth.cs)
