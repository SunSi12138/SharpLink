# RFC-515　连接池、解析器与多集群

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-501](./RFC-501-node.md) · [RFC-508](./RFC-508-proxy.md)

统一静态地址、动态解析、重连及多集群的目标选择和就绪判定。

## 固定会话与可恢复目标各自负责什么

静态地址、连接池、解析器和多集群子客户端目前各有就绪与替换规则。5.0 定义 `Target → EndpointSet → SessionSet`。目标按 Node 内的名称选择。一次选路只在其允许的集群、租户、主体和契约内进行。固定会话不参加重新选路，逻辑目标可为下一笔调用选择新会话。

## 拓扑更新

1. 解析器输出带本地修订的完整端点快照。相同地址但传输策略、目标身份或必需契约不同不能合并。过期修订丢弃。解析失败保留最后一个未过期快照，有效空集合表示主动撤销。
2. 为新增目标启动监督任务。候选只有完成必需方向和契约绑定才计入 Ready。新增命令可以先返回本地已发布，集群替换默认等待候选满足最小就绪条件再交换。替换期限届满保留旧目标。
3. 交换路由后旧集合不再接受新选择。已选未提交的工作重新核对资格；已提交工作按原路完成。并发刷新和用户删除以注册修订裁决，迟到的连接不得复活已删除目标。
4. 会话刷新允许新旧短时重叠，但受配置的最大超额连接数和总预算限制。无超额名额时明确排队或报告不可用。重连使用带抖动的退避，停止后取消拨号和定时器。

## 操作示例与验收

目标有 A、B 两个地址，A 上三条就绪会话，B 尚在握手。此时 ReadyEndpoints 为 1，ReadySessions 为 3。若要求两个端点就绪，`WaitForReadyAsync` 必须继续等待。现有 A 的会话只在应用允许降级服务时可被选择。

对解析结果乱序、名称复用、同一 IP 不同集群、连接池缩容、熔断半开探测和带流刷新做确定性测试。没有配置跨集群回退的账务调用即使原集群归零也不得转入其他集群。记录每个目标的选中次数、拨号并发、排空数和等待时间。

## 5.0 目标配置与诊断

`NodeLimits.MaxTargetSurgeSessions` 限制每个目标在替换期间可增加的连接数。默认只受节点 `MaxSessions` 总额约束，设置为 0 则须先撤回并等待旧连接释放，才能建立新池。预热前为当前池保留配置容量，再扣除其他候选的预留和旧代尚未释放的连接。如果剩余名额不足以同时满足 `MinimumReadyEndpoints` 和 `MinimumReadySessions`，替换直接返回 `Unavailable`，当前修订继续服务。候选优先给不同端点留名额。交换成功后，剩余连接随旧代资源归还逐步补齐。节点的 `MaxHandshakes` 和 `MaxSessions` 同时约束所有目标、直接拨号和入站会话。

`NodeTargetOptions.DialFailureThreshold` 默认为 0，关闭熔断。设置为正数后，同一快照内同一端点的所有拨号任务共享连续失败次数。达到阈值后暂停拨号，等待 `CircuitOpenDuration`（默认 30 秒）再允许一条半开探测。探测完成方向、身份和必需契约检查才恢复其余拨号。失败后重新等待，本地容量拒绝不计为端点故障。原有合格会话仍可按就绪策略使用。

`RpcTarget.Statistics` 在同一注册的多个修订间累计。选中次数按实际提交的物理尝试计，拨号显示当前并发和历史峰值，排空显示进行中和已完成的会话数。`ReadyWaits` 和 `ReadyWaitDuration` 统计已结束的 `WaitForReadyAsync` 调用和累计用时，包含超时与取消。重新注册同名目标从零开始，不在默认遥测中引入目标名或地址标签。

## 4.1 设计依据

- [doc/resilience.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/resilience.md)
- [doc/client-endpoint-selection-policy.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/client-endpoint-selection-policy.md)
- [doc/session-refresh.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/session-refresh.md)
- [src/SharpLink.Client/SharpLinkMultiClusterClient.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Client/SharpLinkMultiClusterClient.cs)
