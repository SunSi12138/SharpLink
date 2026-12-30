# 容量、驻留与内存归属

先区分**允许同时做多少工作**、**协议允许对端在途多少字节**和**本进程保留了多少内存**。限额通常不等于预分配或 RSS 上限。一个 RuntimeContext 可以有多条 Session；同一进程也可以有多个 RuntimeContext、Server、Client 和 codec 实例。先按实际 owner 计数，再做总量估算。

## 已有配置管的是什么

| Owner / 配置入口 | 当前默认与作用 | 不包含什么 |
| --- | --- | --- |
| 每个 RuntimeContext 的 [writer 池](../src/SharpLink.Runtime/BufferWriterPoolOptions.cs)，`UseBufferWriterPool` | `InitialCapacity=1 KiB`，空闲最多 512 个 writer，每个最多保留 64 KiB backing array；三个配置值都须为正，配置的空闲 backing 上限最多 64 MiB。 | 默认 **32 MiB 是空闲数组容量上限，不是预分配**。不含活跃 writer、对象壳或还回 `ArrayPool<byte>.Shared` 后由共享池持有的数组。 |
| 每份已加载的 Runtime 程序集的[大帧数组缓存](../src/SharpLink.Runtime/LargeFrameBufferCache.cs) | 64 位进程中的非可卸载 Runtime 在 writer 归还时清零并临时保留最多 8 个 2 MiB 数组，共 16 MiB，按需使用。每隔 250 ms 检查一次，连续两个检查点间未被租出的数组交还共享池，清空后停表。 | 单独计入进程驻留，不计入 RuntimeContext 的闲置 writer 预算。计时器调度可延迟，交还共享池也不保证立即降低 RSS。 |
| 每个状态映射的 [分条配置](../src/SharpLink.Runtime/RuntimeConcurrencyOptions.cs)，`UseStateStoreConcurrency` | 默认 32 条、请求每条初始容量 8；同一个配置可被多个映射采用。初始容量 0 合法，只是不预留字典条目；锁和字典仍存在。 | 这是初始化与并发形态，不是请求、流或进程内存上限。字典实际槽数也不是简单的 32 × 8。 |
| 每个物理 Client 连接的 [PendingRequests](../src/SharpLink.Runtime/SharpLinkProtocolOptions.cs)，`UseProtocol` | `MaxPendingRequestsPerConnection` 默认 65,536，正的 2 次幂、最多 1,048,576；物理连接构造时捕获，始终是逻辑并发上限。 | 首次重叠前只用内联槽，之后按需分页。不包含活动请求对象、payload 或全局操作池。 |
| 每个 Session 或流的[协议容量](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs)，`UseProtocol` / `UseRuntime` | `MaxConcurrentStreamsPerConnection` 默认 1,024；接收窗口默认 1 MiB/流、16 MiB/连接，正数且连接窗口不小于流窗口。| 流数与 credit 不是等量数组或缓冲预分配。帧、metadata、错误消息大小是报文边界，也不是内存池设置。 |
| 每个 Session 的[本机发送预算](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs)，`UseRuntime` | `MaxSendQueueBytes` 默认按 LowLatency / Balanced / Throughput 取 1 / 8 / 32 MiB，显式值优先；`MaxPreCreditSerializedBytes` 固定默认 4 MiB，不随 profile 或协商窗口变化。两个值都须为正。 | 发送队列额度指已取得额度的编码帧，不包括所有仍在等额度的 writer；pre-credit 预算只管自己的 serialized item owner 和有界等待队列，不是协议 credit。 |
| Server 的连接／握手与活跃调用，[连接准入](../src/SharpLink.Server/Admission/SharpLinkConnectionAdmissionOptions.cs) / [FlowControl](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs) | 默认 1,024 连接、64 握手（未显式设置时约束至连接上限）；显式握手值 0 表示无独立上限。默认 1,024 活跃调用/连接、65,536/Server，须同时满足两层。 | 这些是获取许可的 target，不是对象预分配。用 `UpdateConnectionAdmission` 或 `UpdateCallCapacity` 更新相应 target；降低不抢回已取得的资源。 |
| Server 的[业务 admission](admission-control.md) 和 [byte governor](../src/SharpLink.Server/ServerResourceGovernor.cs) | `UseAdmissionControl` 的排队 count、bytes、delay 默认都为 0（不排队），启用时三项均设正值；OneWay 排队需显式开启；分区默认最多 1,024 个。独立的 `FlowControl` 默认最多 32 个并发解压，以及压缩请求保留、解压后请求在途、准入前流缓冲各自 64 MiB/Server。 | 业务排队额度不涵盖所有流缓冲；稳定的 server-wide 预算不因发布业务 admission 规则而重置。三笔按不同阶段计量，不能不看 ownership 就当成 RSS。 |
| Client 的物理连接和 topology，[固定连接池](../src/SharpLink.Client/SharpLinkConnectionPoolOptions.cs) / [Cluster](../src/SharpLink.Client/SharpLinkClusterOptions.cs) / [MultiCluster](../src/SharpLink.Client/SharpLinkMultiClusterOptions.cs) | 固定单端点 `UseConnectionPool` 默认 min=max=1，范围 1–64；`UseCluster` 默认 64 endpoint、2 个 Ready endpoint 目标、4 个 Ready/Connecting 总预算、每 endpoint 2、另有 4 个 retiring 连接额度。多集群默认 16 slots、64 configured connections 额度、4 个同时物理拨号。 | 已建立连接不占用拨号许可；配置预算不是实际已开连接数，更不是 per-connection 内存上限。更新固定连接池用 `UpdateFixedConnectionPoolSizing`，更新集群用 `UpdateClusterConnectionPoolSizing`。两者都返回结构化结果。 |
| 物理 SharedMemory 连接，[传输选项](../src/SharpLink.Runtime/Transport/SharedMemoryTransportOptions.cs) | `CapacityPerDirectionBytes=null` 随 profile：1 / 8 / 32 MiB；显式容量为 64 KiB–256 MiB 的 2 次幂。连接采用双端请求的较小值 C；[映射长度](../src/SharpLink.Runtime/Transport/SharedMemoryMapping.cs) **2 × C + 4 KiB 头部**。 | 映射大小不等于进程独占驻留；两端映射同一份共享数据。单独测 native、共享页、临时 staging/spill 和共享 byte pool，不以 RSS 求两端简单总和。 |

对于 unsized item，当前[预算实现](../src/SharpLink.Runtime/RpcSession.PreCreditStreaming.cs)还有等待 writer 的成本。设本机 owner 预算为 B、协商最大帧 payload 为 F、本端配置最大流数为 S，则等待名额为 `W = min(S, max(1, floor(B / F)))`。这是活动 payload 的局部预算：sole owner 可以借用一份合法超预算 item；预算和等候 writer 合看为 `max(B, F) + W × F`，不含帧头、实际数组桶取整、其余发送阶段的活跃资源。当 B=F=4 MiB 时这部分至多 8 MiB payload，不是 4 MiB 总内存。

限额的 Build 冻结、发布、物理连接和逻辑调用捕获规则见[限制与调优](limits-and-tuning.md)与[控制面 Result 合同](control-plane-results.md)。这里不新增开关；固定内部槽位也不因可列出就应对外开放。

## 3.3 生成 DTO 精确尺寸快照池（M01）

客户端和服务端可通过 `UseRuntime(o => o.MaxPooledDtoSnapshotBytes = 1024 * 1024)` 配置每个 RuntimeContext 的[快照预算](../src/SharpLink.Runtime/SharpLinkRuntimeOptions.cs)。默认 1 MiB，0 关闭空闲复用，负数在构建时拒绝。普通和按契约解析的新版生成 codec 共用此额度。已有二进制中的旧生成代码沿用原实现，使用新生成器重新编译对应程序集后生效。自定义 provider 未提供运行时预算时不缓存。

每个 codec 首次成功归还时，[按可用额度预留 1 到 8 个槽](../src/SharpLink.Abstractions/RpcGeneratedSnapshotPool.cs)。父子池独立计费。每个激活池按 128 B 计入固定开销和数组头，每槽计入 64 B 的槽元素（含引用和填充）、32 B 壳开销及向上取整到 16 B 的快照字段大小。8 个槽的数组元素共 512 B。线程按托管线程 ID 选择首选槽，未命中时遍历其余槽，支持跨线程归还。字段按托管布局计算，包含内联值类型。即使槽暂时空缺，额度也保留至对应程序集注册释放或上下文处置。额度不足时可在以后的归还中重试。多上下文分别计费。

每个池只接收首次激活时的快照类型。可卸载程序集生成的快照只有在该程序集自己的注册范围内才能复用。通过公开工厂直接传入根 provider 或其他程序集的 provider 时，这类快照用完即丢弃。手动归还的可回收闭合泛型也不入池，以免经类型实参阻止插件卸载。

归还前先释放子快照，再清空全部字段。池满、并发激活、额度不足或所有者已退出时可以直接丢弃空壳。快照仍能按需创建，精确尺寸写入和 getter 单次取值语义保持不变。预算只约束激活池的预留估算值，另计在途快照、未激活的 codec 句柄及上下文管理对象。实际堆占用和 RSS 需独立测量。下文 3.0 的 Bag 观测仅适用于当时的生成代码。

## TCP 空闲连接的接收缓冲

4.1 的[内建明文 TCP 读取器](../src/SharpLink.Runtime/Transport/TcpReadStream.cs)在连接初期先用空缓冲等待套接字可读，再让管道租用 16 KiB 的接收缓冲。连续 32 次探测之间的间隔都小于 100 ms 时，后续读取跳过额外的就绪等待。下次探测发现间隔已达 100 ms，就重新启用等待。TLS、UDS 和命名管道保留各自的读取方式。

空闲时间由读取器在下次工作时检查。繁忙连接转为空闲时，已开始的读取仍可能持有一块缓冲，直到有数据或心跳到达、取消读取或关闭连接。应用还未消费的数据依然由管道持有。估算内存时，应分别观察冷连接、突发后的连接和完整心跳周期后的驻留量，并将操作系统套接字缓冲与托管内存分开。

客户端从连接池移除连接后，排空中的连接仍拥有其清单。实际断开或拨号失败清理时，客户端按会话身份从目录和快照中删除该条目，无需等待其他连接发布新目录。

## PendingRequests 按需分页（M02）

[每条物理连接的请求表](../src/SharpLink.Runtime/Pending/OutboundPendingTable.Storage.cs)在首次重叠时才建立页目录，原请求留在内联槽。新请求先将 ID 右移一位，再用掩码定位并核对完整 ID，每页最多 256 个引用槽。容量小于 256 时只开一张等于容量的页。4.1 将目录按每组 16 张页拆分。首次重叠建立根数组，注册首次触及某组时才建立该组的页引用、占用计数和待归还计数三个等长数组。容量不足一组时数组长度取实际页数。空组不会因迟到响应或超时扫描而创建。已发布的组一直保留到请求表退出，以保证并发扫描和登记使用相同的引用计数。请求分散时会涉及更多页，满载仍可能触及全部 65,536 个槽，并另有目录和数组头开销。

登记、在途调用和全表扫描会临时占用页。热页可累积至多 255 次调用归还，在换页、空闲回收或关闭时批量扣减。计数达到上限或有争用时直接扣减。普通连接排空后最多保留一张已挂载热页和一张备用空页，供后续 ID 跨页时复用。按默认容量估算，全部目录组已启用时，目录和页的数组载荷合计最多约 8.125 KiB。

为复用反复出现的 1,024 请求突发，容量大于 512 且开页时已预留的请求数超过 256 的连接会额外缓存最多六张空页，默认容量下全部目录组与页的数组载荷合计最多约 20.125 KiB。连续 16 次开页时预留数均不超过 256 就释放额外缓存。客户端还会在现有心跳发送后检查空闲状态。4.1 起，连续两次检查均无未决请求且期间没有新的入表登记时，若有备用页或额外缓存，先释放这些缓存，只留热页与目录。仅有热页时，同样两次空闲检查就尝试释放热页。并发登记与扫描持有的页仍受引用计数保护。若开页锁正忙，留待下次心跳重试。检查复用原有心跳，默认间隔 10 秒。普通单向调用只取请求序号，不重置空闲采样。需要登记未决请求的单向客户端流调用会重置采样。关闭时释放所有缓存页，目录随请求表退出。上述估算不含表对象、数组头、缓存索引、活动请求和操作池，实际托管堆和 RSS 需单独测量。

按 64 位进程和默认容量，根数组有 16 项，每个已启用的组有 16 项，热页有 256 项。以下静态估算只统计数组内容，不计对象头、分组对象及其他字段。

| 已触及的目录范围 | 目录数组内容 | 1,000 条连接各留一张热页 | 1,000 条连接空页全部释放 |
| --- | --- | --- | --- |
| 4.0 已分页的表 | 256 × (8 + 4 + 4) = 4,096 B | 5.859 MiB | 4.0 保留热页 |
| 4.1 仅触及第一组 | 16 × 8 + 16 × (8 + 4 + 4) = 384 B | 2.319 MiB | 0.366 MiB |
| 4.1 全部组都已触及 | 16 × 8 + 256 × (8 + 4 + 4) = 4,224 B | 5.981 MiB | 4.028 MiB |

跨越全部组后，比原来多一个根数组和分组开销。空页全部释放后，下一次调用将按需重新申请一张页，逻辑并发上限和完整请求 ID 校验保持不变。

## 历史版本的两条已测驻留边界

| 项目 | 已验证 | 还不能据此决定 |
| --- | --- | --- |
| M02：旧版物理连接的 PendingRequests 扁平表 | [隔离 Linux x64/.NET 10.0.15 实测](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7610444317)：预热后恰两请求重叠，发起线程第二次登记分配 **524,312 B**；同一张已晋升表再次重叠的对照为 **0 B**。其中 65,536 × 8 = 524,288 B 是引用载荷。排空/消费后槽已清空但数组不缩；Dispose 后仍持表则仍保留，释放所有强根后 table+array 的弱引用可回收。 | 不是每 RPC 或所有连接的固定成本。先量实际连接**有多少曾晋升、晋升后全空持续多久**。分页版本需在首次重叠、长期 ID 回绕和突发排空后分别核对保留量。 |
| M01：生成 DTO 快照池 | [同版本隔离实测](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7610487409)：4 份并发嵌套捕获归还后，一个父 codec 和一个实际子 codec 各保留 **4 个已清空壳**，12/12 个业务对象弱引用回收，8/8 个壳仍由池持有。子池须独立计量；父壳不会把归还的子壳或 DTO 数据继续挂住。 | 两个小池的空壳计数不是对象字节、RSS 或安全 cap。后续测各 codec 壳、Bag/Backing 高水位和未归还快照；不要用快照条目乘业务 payload。 |

内部操作、dispatcher、取消状态、deadline、SHM staging/spill 和 BCL 泛型状态机仍按 [#1103 的对应项](https://github.com/SunSi12138/SharpLink/issues/1103)记录。按具体 owner、封闭泛型类型及运行时区分；不把源码槽数当成实测对象数，不把共享池的 bytes 重复归给 SharpLink owner。

## 3.0 容量裁决与发布验收

以下是 [#1213](https://github.com/SunSi12138/SharpLink/issues/1213) 的当前裁决；[#1103](https://github.com/SunSi12138/SharpLink/issues/1103) 保留逐项源码、测量与后续问题。现有公开配置及默认值不变，不按槽位数量增设同义配置。

| 原条目 | 3.0 裁决与证据 |
| --- | --- |
| M01：生成 DTO 快照池 | **有条件保留现实现。** [每 codec 实例的 `ConcurrentBag`](https://github.com/SunSi12138/SharpLink/blob/b8eb765fc4fbf5c4a448fc9f1bb36c76be1d2553/src/SharpLink.Generator/RpcGenerator.DtoCodecEmitter.cs#L19-L34) 在清理快照后仍无显式条目或字节上限。已有[真实 TCP 峰值、空闲与退场证据](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7631206722)：排空后仍保留清空的快照壳及引用数组，随测试 owner 退出可回收；这不是驻留总字节或泄漏结论。[8 槽试验](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7631418726) 界住了候选的空闲条目，但整链 CPU 对照未能放行，未采用。不能把 8 视为现有上限或计划默认值。 |
| M02：客户端 PendingRequests | **保留现逻辑并发和存储策略。** 默认 65,536 槽的逻辑上限可配置；[真实 TCP 对照](https://github.com/SunSi12138/SharpLink/issues/1103#issuecomment-7631206722) 中只有实际发生重叠的物理连接建表，排空不缩，释放 owner 后可回收。不按每条连接都物化估算实际驻留；若以后有代表性的晋升比例和长空闲证据，再评估不降低并发的存储结构。 |
| M03–M08：结果／状态机／准入／计时 owner | **保留当前边界与退化路径。** M03 随生成 Stub/闭合结果类型放大，M04 随 BCL 的闭合状态机、运行时和实际使用扩张；已核对的生成结果池及 collectible-aware 状态机 builder 都会绕过相应的可收集类型。M05 按物理 Server 连接内联，M06 按 Client 懒建，M07 的共享 race 池和调度器分别有界、M08 是一个整体有界的分片池，不把总上限再乘分片数。源容量不是多类型、跨运行时或 owner 退出后的实测。 |
| M09–M13：传输、流、操作及缓冲 | **保留当前边界。** M09 分开算 SHM staging/spill 空壳和共享数组；M10 分开算每闭合类型的 dispatcher 与每条连接的双向流控池；M11 分开算每闭合结果类型操作池与共享 PendingCall 池；M12 已有每 RuntimeContext 的 writer backing 配置；M13 [压缩和解压](https://github.com/SunSi12138/SharpLink/blob/b8eb765fc4fbf5c4a448fc9f1bb36c76be1d2553/src/SharpLink.Compression.Zstd/SharpLinkZstdCompressionProvider.cs#L70-L162) 都在该次调用释放原生 context，不新增常驻原生池。工作集、静态池及运行时/原生分配器的保留仍分开记录。 |

[#1194 的最终候选](https://github.com/SunSi12138/SharpLink/issues/1194) 须对 M01 补齐可复验的保留边界：分别固定 RuntimeContext、codec（父/子分计）、活跃快照峰值和 workload；用相同输入与存活 owner 重复突发、物理排空和空闲采样，并对照固定工作线程与跨线程归还。报告实际触及的工作线程数、空闲壳数、引用数组容量、空闲后仍存活的 managed 对象；分别核对不再保留业务 payload，以及 owner 退出（动态场景含可收集 ALC）后的回收。不要把 BCL 共享缓冲或进程 RSS 当作 M01 数值。M02 则记录发生晋升的连接比例、晋升后全空的时长与关连接后释放，不用串行/单连接场景替代实际连接 mix。

可随活跃峰值或 owner 数变化的高水位，不等于固定工作负载下的持续增长。预热后，在支持范围内固定上述边界且每轮已物理排空的条件下，若空闲保留仍持续增长而不能收敛，或退出后仍有异常的强引用，则 **阻断 3.0 发版并回到 M01 整改**。若在所测平台与负载范围内确认驻留趋于稳定，保留原始收据和适用范围再裁定；此处不凭旧局部数据指定数值预算。其余适用 owner 的整合驻留、平台/.NET 10/11、JIT/AOT、TCP/SHM 与分配/性能验收仍按 #1194 执行，不能用此裁决替代。

## 何时改容量或回收策略

1. 先记录测试树、运行时、传输、物理连接/类型数、触发路径和配置。分开记逻辑限额、引用/字节容量、活跃占用、回池后保留及共享缓冲。
2. 同条件取**冷启动、持续负载、突发结束后的空闲点、owner Dispose 或 collectible ALC 退出后**的值；有等待、取消、异常时核对直到物理读取/写入/归还完成，不只看 caller 已完成。分别报告 managed 活对象与分配率、native/共享映射及 RSS；即使 GC 可回收，也不保证 RSS 同步回落。
3. 只有在代表性 workload 证实了高水位或长期空闲成本后，才选按需表示、预算或空闲回落。候选应有明确的 owner、耗尽行为和安全归还点，不下调原逻辑并发、不消耗额外热路径复杂度去节省未证实的驻留。采用前按受影响路径验吞吐、CPU、尾延迟、分配和容量公平性。

本文记录当前合同、容量裁决和验收条件，不代表已完成全部驻留验证，也不新增默认上限。
