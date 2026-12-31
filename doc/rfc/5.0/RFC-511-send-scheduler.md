# RFC-511　发送调度与容量核算

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-510](./RFC-510-streams.md)

持续业务压力下保证响应与控制消息推进，并约束每一份驻留字节。

## 共享发送器的进度保证

4.1 已经有响应和控制预留。统一双向后，如果两端各自用上传填满队列并等待回调确认，纯 FIFO 会让释放容量的消息排在业务数据后面。每条有序会话保留唯一写者，将帧划分为必要控制、响应、普通请求和批量数据。优先级由本地消息类型推导。

## 可核算的容量

令硬上限为 B，控制预留 C、响应预留 R，要求 `0 < C + R < B` 且二者分别足以容纳最小进度消息。判定使用所有类别的已占总量 Q，计入已获批但尚未写入通道、已排队和正在批量提交的本地持有帧。

| 欲提交类别 | 申请 n 字节必须满足 |
|---|---|
| 普通、批量 | `Q + n ≤ B − C − R` |
| 响应 | `Q + n ≤ B − C` |
| 控制 | `Q + n ≤ B` |

例如 B=64 KiB、C=4 KiB、R=8 KiB 时，普通工作最多占 52 KiB。单帧超过本类永久上限时立即返回容量错误，禁止永久挂起。控制消息也需按协议限制尺寸。过大的清单拆成有界事务或拒绝更新，不允许借控制优先级绕过上限。

## 因果次序和公平性

只有前置条件满足的帧才能进入可选集合。Cancel 不可超过对应请求，流尾不可超过本流数据，GoAway 的最后边界必须覆盖已提交的请求头。候选请求在实际出队排序后分配线上的编号。先取消未上线请求则撤回本地工作。控制突发后按字节轮转服务响应、普通请求与大流。建议每 16 个连续高优先级帧检查一次低优先级可运行工作，具体阈值由对照测试决定。

写失败时停止新预留，回收已选批次、各队列和预留后尚未发布的所有者，唤醒全部容量等待者。传输接管的缓冲以传输归还点单独计量。停止后发布的延迟写者须退费且不得复活通道。

## 验收

注入容量占满、持续响应风暴、读写各自阻塞和队列新建时停止。检查 10 万帧混合负载的字节总账、每类最长等待、未完成刷新数和租约。测试条件须保证传输仍可写；对完全停写的对端，使用控制期限结束会话，不承诺无条件进度。

## 4.1 设计依据

- [src/SharpLink.Runtime/RpcSession.SendPump.Lanes.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/src/SharpLink.Runtime/RpcSession.SendPump.Lanes.cs)
- [test/SharpLink.UnitTests/Runtime/SendPumpProgressIsolationTests.cs](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/test/SharpLink.UnitTests/Runtime/SendPumpProgressIsolationTests.cs)
- [doc/resource-capacity-and-retention.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/resource-capacity-and-retention.md)
