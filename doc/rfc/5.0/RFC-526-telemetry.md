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

## 读取一次失败

通过 `NodeTelemetry.ActivitySource` 订阅 `SharpLink` 活动。请求详细采样时，每个失败的 `rpc.call` 和 `rpc.attempt` 在结束前各追加一个 `rpc.failure` 事件。只看调用方的最终结果时，选择 `ActivityKind.Client` 的 `rpc.call`。示例在监听器存活期间读取这些事件。

```csharp
using System.Diagnostics;
using SharpLink;

var nodeSource = NodeTelemetry.ActivitySource;
using var listener = new ActivityListener
{
    ShouldListenTo = source => source == nodeSource,
    Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllDataAndRecorded,
    ActivityStopped = activity =>
    {
        if (activity.OperationName != "rpc.call" || activity.Kind != ActivityKind.Client) return;
        foreach (var item in activity.Events.Where(e => e.Name == "rpc.failure"))
        {
            var fields = item.Tags.ToDictionary(pair => pair.Key, pair => pair.Value);
            Console.WriteLine($"{fields["code"]}/{fields["detail_code"]} {fields["stage"]} " +
                $"unknown={fields["outcome_unknown"]}");
        }
    }
};
ActivitySource.AddActivityListener(listener);
```

| 事件字段 | 类型 | 含义 |
|---|---|---|
| `code` | Int32 | `SharpLinkErrorCode` 数值。调用方取消对应 `Cancelled`，本地框架超时对应 `DeadlineExceeded` |
| `detail_code` | Int32 | 当前 Code 下的 0 至 65535。0 表示未指定，未知值原样保留 |
| `stage` | String | `Prepare`、`Interceptor`、`Encode`、`Admission`、`Queue`、`Write`、`AwaitReply`、`RemoteReply`、`Decode`、`Upload`、`Stream`、`Backoff` 或 `Execute` |
| `source` | String | `caller`、`deadline`、`transport`、`remote`、`framework` 或 `application`。只表达当前节点可以确认的来源 |
| `attempt` | Int32 | 出站尝试从 1 计数，首次选择前为 0，退避沿用刚结束的序号。入站每次只观察本跳请求，记 1 |
| `submitted` | Boolean | 所属尝试已取得写入权，或本端已收到入站请求。不能凭此判断对端业务已执行 |
| `outcome_unknown` | Boolean | 本跳无法确认 RPC 结果。逻辑调用还考虑此前失去回执的尝试 |

收到有效远端错误时，出站事件的来源为 `remote`。自动准备期间收到有效的绑定拒绝时，首次调用的逻辑事件记 `Prepare`、尝试 0、未提交、结果已知，不创建业务尝试。本跳准入拒绝标记将其归入 `Admission`。业务返回相同的 Code 和 Detail 仍为 `RemoteReply`。当 `GoAway` 明确排除本次请求时，事件记录 `Admission` 和 `transport`，该尝试已提交且结果已知。已收到成功响应后，本地解码可能失败，此时尝试可以成功而逻辑调用失败。已提交的调用在收到有效终态前取消，或流在交付部分数据后中断，结果可能未知。已知 RPC 终态也不能证明业务已回滚。

这些字段只出现在事件中，不增加指标维度。原有 `rpc.stage` 仍用于区分尝试是否提交及队列类别。事件不含异常消息、请求参数或身份信息。采样覆盖已建立节点活动的原生调用、共用节点通道的动态调用及 JSON-RPC 挂载节点的入站调用。进入通道前的参数校验、独立 JSON 处理器和反向 JSON 回调没有此节点活动。仅监听 Meter 或未采样时没有失败事件，不能根据事件缺失判断成功，也不能用事件决定重试。

## 健康判断

Node 存活只检查自身调度和致命故障。本地可服务性检查必需入口是否开放及所需服务是否已发布。远端就绪按目标组核对就绪端点和必需授权。业务健康探针另行调用，设独立期限，不计入灰度样本。外部健康检查按配置组合这些信号，报告阻塞阶段。

## 验收

构造一笔 A 到 B 的调用，B 回调 A 一次。两端总共应有两个出站、两个入站逻辑记录。再给外层请求插入一次未发出的失败尝试，入站数不变。用数万个身份更替测试维度上限。分别在关闭、仅 Meter、详细采样下测吞吐与分配；校验停止后无仍引用可回收模块的观测回调。

## 4.1 设计依据

- [doc/observability.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/observability.md)
- [doc/observability-contract-ledger.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/observability-contract-ledger.md)
- [doc/health-probe-contract.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/health-probe-contract.md)
- [src/SharpLink.Client/SharpLinkClient.CallControlTelemetry.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Client/SharpLinkClient.CallControlTelemetry.cs)
