# 容量、驻留与内存归属

先区分**允许同时做多少工作**、**协议允许对端在途多少字节**和**本进程保留了多少内存**。限额通常不等于预分配或 RSS 上限。一个 RuntimeContext 可以有多条 Session；同一进程也可以有多个 RuntimeContext、Server、Client 和 codec 实例。先按实际 owner 计数，再做总量估算。

## 已有配置管的是什么

| Owner / 配置入口 | 当前默认与作用 | 不包含什么 |
| --- | --- | --- |
| 每个 RuntimeContext 的 [writer 池](../src/SharpLink.Runtime/BufferWriterPoolOptions.cs)，`UseBufferWriterPool` | `InitialCapacity=1 KiB`，空闲最多 512 个 writer，每个最多保留 64 KiB backing array；三个配置值都须为正，配置的空闲 backing 上限最多 64 MiB。 | 默认 **32 MiB 是空闲数组容量上限，不是预分配**。不含活跃 writer、对象壳或还回 `ArrayPool<byte>.Shared` 后由共享池持有的数组。 |
| 每个状态映射的 [分条配置](../src/SharpLink.Runtime/RuntimeConcurrencyOptions.cs)，`UseStateStoreConcurrency` | 默认 32 条、请求每条初始容量 8；同一个配置可被多个映射采用。初始容量 0 合法，只是不预留字典条目；锁和字典仍存在。 | 这是初始化与并发形态，不是请求、流或进程内存上限。字典实际槽数也不是简单的 32 × 8。 |
| 每个物理 Client 连接的 [PendingRequests](../src/SharpLink.Runtime/SharpLinkProtocolOptions.cs)，`UseProtocol` | `MaxPendingRequestsPerConnection` 默认 65,536，正的 2 次幂、最多 1,048,576；物理连接构造时捕获，始终是逻辑并发上限。 | 空闲或一直串行的连接不建扁平表；首次重叠建表的成本见下文。不包含活动请求对象、payload 或全局操作池。 |
| 每个 Session 或流的[协议容量](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs)，`UseProtocol` / `UseRuntime` | `MaxConcurrentStreamsPerConnection` 默认 1,024；接收窗口默认 1 MiB/流、16 MiB/连接，正数且连接窗口不小于流窗口。| 流数与 credit 不是等量数组或缓冲预分配。帧、metadata、错误消息大小是报文边界，也不是内存池设置。 |
| 每个 Session 的[本机发送预算](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs)，`UseRuntime` | `MaxSendQueueBytes` 默认按 LowLatency / Balanced / Throughput 取 1 / 8 / 32 MiB，显式值优先；`MaxPreCreditSerializedBytes` 固定默认 4 MiB，不随 profile 或协商窗口变化。两个值都须为正。 | 发送队列额度指已取得额度的编码帧，不包括所有仍在等额度的 writer；pre-credit 预算只管自己的 serialized item owner 和有界等待队列，不是协议 credit。 |
| Server 的连接／握手与活跃调用，[连接准入](../src/SharpLink.Server/Admission/SharpLinkConnectionAdmissionOptions.cs) / [FlowControl](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs) | 默认 1,024 连接、64 握手（未显式设置时约束至连接上限）；显式握手值 0 表示无独立上限。默认 1,024 活跃调用/连接、65,536/Server，须同时满足两层。 | 这些是获取许可的 target，不是对象预分配。用 `TryUpdateConnectionAdmission` 或 `TryUpdateCallCapacity` 更新相应 target；降低不抢回已取得的资源。 |
| Server 的[业务 admission](admission-control.md) 和 [byte governor](../src/SharpLink.Server/ServerResourceGovernor.cs) | `UseAdmissionControl` 的排队 count、bytes、delay 默认都为 0（不排队），启用时三项均设正值；OneWay 排队需显式开启；分区默认最多 1,024 个。独立的 `FlowControl` 默认最多 32 个并发解压，以及压缩请求保留、解压后请求在途、准入前流缓冲各自 64 MiB/Server。 | 业务排队额度不涵盖所有流缓冲；稳定的 server-wide 预算不因发布业务 admission 规则而重置。三笔按不同阶段计量，不能不看 ownership 就当成 RSS。 |
| Client 的物理连接和 topology，[固定连接池](../src/SharpLink.Client/SharpLinkConnectionPoolOptions.cs) / [Cluster](../src/SharpLink.Client/SharpLinkClusterOptions.cs) / [MultiCluster](../src/SharpLink.Client/SharpLinkMultiClusterOptions.cs) | 固定单端点 `UseConnectionPool` 默认 min=max=1，范围 1–64；`UseCluster` 默认 64 endpoint、2 个 Ready endpoint 目标、4 个 Ready/Connecting 总预算、每 endpoint 2、另有 4 个 retiring 连接额度。多集群默认 16 slots、64 configured connections 额度、4 个同时物理拨号。 | 已建立连接不占用拨号许可；配置预算不是实际已开连接数，更不是 per-connection 内存上限。固定连接池与集群的 `TryUpdate…ConnectionPoolSizing` 更新入口不同。 |
| 物理 SharedMemory 连接，[传输选项](../src/SharpLink.Runtime/Transport/SharedMemoryTransportOptions.cs) | `CapacityPerDirectionBytes=null` 随 profile：1 / 8 / 32 MiB；显式容量为 64 KiB–256 MiB 的 2 次幂。连接采用双端请求的较小值 C；[映射长度](../src/SharpLink.Runtime/Transport/SharedMemoryMapping.cs) **2 × C + 4 KiB 头部**。 | 映射大小不等于进程独占驻留；两端映射同一份共享数据。单独测 native、共享页、临时 staging/spill 和共享 byte pool，不以 RSS 求两端简单总和。 |

对于 unsized item，当前[预算实现](../src/SharpLink.Runtime/RpcSession.PreCreditStreaming.cs)还有等待 writer 的成本。设本机 owner 预算为 B、协商最大帧 payload 为 F、本端配置最大流数为 S，则等待名额为 `W = min(S, max(1, floor(B / F)))`。这是活动 payload 的局部预算：sole owner 可以借用一份合法超预算 item；预算和等候 writer 合看为 `max(B, F) + W × F`，不含帧头、实际数组桶取整、其余发送阶段的活跃资源。当 B=F=4 MiB 时这部分至多 8 MiB payload，不是 4 MiB 总内存。

限额的 Build 冻结、发布、物理连接和逻辑调用捕获规则见[限制与调优](limits-and-tuning.md)与[控制面 Result 合同](control-plane-results.md)。这里不新增开关；固定内部槽位也不因可列出就应对外开放。

## 两条已测的驻留边界

| 项目 | 已验证 | 还不能据此决定 |
| --- | --- | --- |
| M02：物理连接的 PendingRequests 扁平表 | [隔离 Linux x64/.NET 10.0.15 实测](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7610444317)：预热后恰两请求重叠，发起线程第二次登记分配 **524,312 B**；同一张已晋升表再次重叠的对照为 **0 B**。其中 65,536 × 8 = 524,288 B 是引用载荷。排空/消费后槽已清空但数组不缩；Dispose 后仍持表则仍保留，释放所有强根后 table+array 的弱引用可回收。 | 不是每 RPC 或所有连接的固定成本。先量实际连接**有多少曾晋升、晋升后全空持续多久**。如需分段/回落，要同时保原并发和完整请求 ID 校验；长期 ID 环绕会扫过段，不能只测首次建小页。 |
| M01：生成 DTO 快照池 | [同版本隔离实测](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7610487409)：4 份并发嵌套捕获归还后，一个父 codec 和一个实际子 codec 各保留 **4 个已清空壳**，12/12 个业务对象弱引用回收，8/8 个壳仍由池持有。子池须独立计量；父壳不会把归还的子壳或 DTO 数据继续挂住。 | 两个小池的空壳计数不是对象字节、RSS 或安全 cap。后续测各 codec 壳、Bag/Backing 高水位和未归还快照；不要用快照条目乘业务 payload。 |

内部操作、dispatcher、取消状态、deadline、SHM staging/spill 和 BCL 泛型状态机仍按 [#1103 的对应项](https://github.com/SunSi12138/SharpLink/issues/1103)记录。按具体 owner、封闭泛型类型及运行时区分；不把源码槽数当成实测对象数，不把共享池的 bytes 重复归给 SharpLink owner。

## 何时改容量或回收策略

1. 先记录测试树、运行时、传输、物理连接/类型数、触发路径和配置。分开记逻辑限额、引用/字节容量、活跃占用、回池后保留及共享缓冲。
2. 同条件取**冷启动、持续负载、突发结束后的空闲点、owner Dispose 或 collectible ALC 退出后**的值；有等待、取消、异常时核对直到物理读取/写入/归还完成，不只看 caller 已完成。分别报告 managed 活对象与分配率、native/共享映射及 RSS；即使 GC 可回收，也不保证 RSS 同步回落。
3. 只有在代表性 workload 证实了高水位或长期空闲成本后，才选按需表示、预算或空闲回落。候选应有明确的 owner、耗尽行为和安全归还点，不下调原逻辑并发、不消耗额外热路径复杂度去节省未证实的驻留。采用前按受影响路径验吞吐、CPU、尾延迟、分配和容量公平性。

本文只记录现有合同与测量条件，不代表全量池审计已完成，也不新增默认上限。
