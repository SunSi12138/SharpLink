# SharpLink 5.0 验收进度

[Issue #1502](https://github.com/SunSi12138/SharpLink/issues/1502) · [草稿 PR #1503](https://github.com/SunSi12138/SharpLink/pull/1503) · [全部设计](README.md)

起点为 `e42a88f3`。下表记录逐项静态核查的结果和仍需提交的证据。修复或单项测试成功均不代表整份 RFC 通过。未完成独立复审和完整矩阵前保持草稿，不合并、不发布。

## 工作记录

- `e42a88f3` 的四个失败作业中，sessions 和 regression (current) 的 .NET 10 离线子进程未携带 Logging.Abstractions 解析出的 DiagnosticSource 11。package-smoke 和 trial 发现两个 TFM 的 MountSchemasAsync 首参已换为 PeerSession。
- `22478dcd` 补齐离线子进程的 DLL 清单，审阅网关签名并同步 5.0 API 基线和迁移记录。原公开 API 逐字比较保留。
- 独立高推理初审覆盖 501–530，结论为阻断。下表列出实现路径和待验证情形。初审对象为起点代码，最终候选须另行审查。
- 性能只接受 `v3.3.0`（`a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`）与候选在同一台机器、同一运行时和负载下的各自同版双端结果。未运行、跳过、不支持和失败分别记录。无对照场景只列绝对值。

## 已核对的运行

各行仅覆盖列出的提交和检查。每次改动后须重跑对应作业。全套回归的固定计数只随实际新增用例更新，仍要求零失败、零跳过。

| 提交 | 证据 | 结果与限制 |
|---|---|---|
| `22478dcd` | [Package Smoke](https://github.com/SunSi12138/SharpLink/actions/runs/52978133943)、[5.0 packages and sessions](https://github.com/SunSi12138/SharpLink/actions/runs/52978133886) | 原始依赖和 API 故障消失。整套回归旧计数与实际数量不符，未通过 |
| `aa1f3511` | [五轮同机工具](../../../eng/perf/v5/README.md) 的 full 计划，Linux x64，CPU 0–3 | **Failed**。第 47/220 个进程 `c04-r03-0-candidate` 在 256 B Unary 并发 128 时遇到 ResourceExhausted。停止采集，未插补样本 |
| `49696f91` | [回归作业](https://github.com/SunSi12138/SharpLink/actions/runs/52980414166/job/164037923562) | Linux 单元 3543/3543、集成 1552/1552，零跳过 |
| `49696f91` | [同批包与会话](https://github.com/SunSi12138/SharpLink/actions/runs/52980414252)、[裁剪与 NativeAOT](https://github.com/SunSi12138/SharpLink/actions/runs/52980414121)、[包消费](https://github.com/SunSi12138/SharpLink/actions/runs/52980414199) | 通过。包括 Linux 和 Windows 的 net10.0、net11.0 真 QUIC、Windows 实包和两目标的 Node 体积作业。该提交的 Fast 格式检查失败 |
| `c4024142` | 79 项离线门禁测试和 Linux 短探针 | 修正 60 分钟收据路径，分别检查包与符号，等待双端物理清理。开发探针 10.27 秒、3 轮、6 个会话，残留会话和租约均为零。正式连续长稳仍待运行 |
| `c7b3cd9a` | [草稿 CI](https://github.com/SunSi12138/SharpLink/actions/runs/52981850460) | 重验必需绑定，按实际写入时点区分未提交与结果未知，补充选代授权、流终态、代次健康和归还时机。新选代向量存在一处格式错误，修复后须再跑 |
| `8ec8385c` | [包与会话](https://github.com/SunSi12138/SharpLink/actions/runs/52982686453) | 独立包消费、静态与动态进程、公开 API、两系统与两个 TFM 的 QUIC 通过。完整 Linux 回归 3544 个单元和 1573 个集成用例通过 |
| `8ec8385c` | [完整对照](measurements/8ec8385c.md)，与 `v3.3.0` 同机交错各五轮 | **Review**。220 个进程完成，业务校验无误。27 格中 7 格通过、10 格需复核、10 格对照不支持。独立回放结果一致，退出码 2 |
| `67a6c200` | [传输与实包](https://github.com/SunSi12138/SharpLink/actions/runs/52983938327) | 目标方向及解析期限、CLI 超时和取消。Ubuntu 的两种 TFM 均运行 TCP/TLS、共享及独占 QUIC 的回环和弱网采集，工件分别为 v5-transports-net10.0、v5-transports-net11.0 |
| `67a6c200` | [快照所有权回归工件](https://github.com/SunSi12138/SharpLink/actions/runs/52983938089) | 3543/3544 通过。握手拒绝在传输 DisposeAsync 期间已观察到关闭次数，连接许可在随后的 finally 才归还。`0ed7f9cc` 在断言前等待清理，保留精确计数，待重跑 |
| `0da34176` | [完整 Linux 集成回归](https://github.com/SunSi12138/SharpLink/actions/runs/52986727804/job/164058968193)、[快照所有权](https://github.com/SunSi12138/SharpLink/actions/runs/52986727655/job/164058967019) | 1611/1611，零跳过。此前握手拒绝的时序失败已通过。两种运行时的实包、API 和传输作业通过 |
| `b02a77d8` 及选路修复工作树 | 独立对端与网关、Node、CLI 定向执行 | 首轮 169/175，私有契约不应出现在可发现目录。加入独立公开契约，保留私有契约查漏，后续 183/183 通过。Python、Node.js 双向 WebSocket、两种 stdio、挂载和异常路径通过 Debug smoke |
| `5a7c1d4c` 后续工作树 | Node 与网关 179/179，零跳过 | 含 6 路原生和 6 路网关共用容量 8、收紧至 3、拒绝计数、停止时回收新旧代次、模块组缺依赖。此轮为本地开发验证，最终候选仍需全量编译、分析和回归 |
| `e9a3a1fd` 对应隔离补丁 | 生成器与独立 7 包消费 | Roslyn 5.13.0 从同一快照修改一个 DTO 字段，35/79 节点、4 个文件受影响。Linux x64 .NET 10、11 静态、Emit 和无契约程序集的 NativeAOT 消费者核对身份和双输入结果 73、64。首次 .NET 10 原生编译无诊断退出，关闭本次命令共享编译后重试通过 |
| `9f0a777c` | [包、QUIC 与会话](https://github.com/SunSi12138/SharpLink/actions/runs/52988871564)、[Linux 串行回归](https://github.com/SunSi12138/SharpLink/actions/runs/52988871564/job/164066092304) | 18 个 PR 工作流通过。集成 1622/1622，零跳过。含 Windows、Linux × .NET 10、11 QUIC、7 包消费、API 基线及 NativeAOT。Roslyn 清单首次本地检查因扫描时仓库变更退出，固定提交重跑该组 10/10。 |

主包按 RFC-527 退至 `SharpLink.Core`。[现有 SharpLink 包](https://www.nuget.org/packages/SharpLink/) 属于其他项目。查询未列出备用名称不能证明具有发布权限，未尝试占位或发布。

### 性能排错

首轮完整计划未通过。前两格闭环 Unary 的按轮配对吞吐中位变化约为 −28.2%（并发 1）、−44.6%（并发 8），P99 变化约为 +21.0%、+83.5%，均需复测。独立排错时，服务已进入 2658 次业务，客户端已收 2652 个响应，但活动许可仍为 256 个。物理发送已完成的调用等待续体执行，仍占用业务配额。现将已序列化响应移交给发送队列，业务及作用域清理完即归还业务许可，发送字节和物理调用跟踪保留至写入完成。未提高并发额度。

修复中的源文件快照单独复现 23 组负载，包含 12 轮并发 128 × 8192 次闭环调用，均完成业务校验。并行构建期间的排错不能替代同机重测。后续以完整候选 SHA 重新交错采集，归档原始样本与命令，逐项列出复核线和不支持的格子。

第二轮完整计划的候选为 `8ec8385c45d09c329f667f31f3d5e99160d15621`。归档 `SharpLink-5.0-v3.3.0-8ec8385c45.tar.gz` 含 220 份原始输出、构建和运行日志、环境清单、汇总及回放结果，SHA-256 为 `58b854abe1aad3daf1a9a6a20e01e7b6c692f029ac528facd3a040201fb27390`。复核项包括一元调用、高并发的排队尾延迟、流项逐次往返信用以及 1 MiB 载荷复制。内存下降不能抵消吞吐与延迟回退。后续修改须重新实测，禁止沿用此收据。

### 本轮复审核对

- 逻辑选路先按方法授权筛选，控制通道按确切绑定释放路由，迟到的旧错误不能移除新绑定。目标撤销跟踪尚未发布的候选和解析工作。
- 网关输出、上传及双工都要求单独协商 `streams/1`，成功和错误只使用原请求 ID 终结。已移除旧 `streamId` 通道。复审继续检查反向上传物理排空、挂载重建和外部客户端的本地失败处理。
- 发送侧最多合并 16 个已经就绪的小帧，逐帧核对有效期、撤销与授权。未压缩的定长标量在首项交付且读者继续读取后可批量授信。所有批次共享至多一个协商帧的预留，单窗口和压缩仍逐项授信。隔离 Node 65/65 通过，含不同执行计划互通和暂停回收。七个单版开发负载仅用于检查结果，不能替代正式五轮实测。
- 观测开销探针每组独立启动和清理会话，轮换 3 种模式各 5 次，分别校验租约取得和归还。正式数据和下一次全量同机对照分开保存。

### `9f0a777c` 同机五轮与独立包验证

[完整报告](measurements/9f0a777c.md)对应提交 `9f0a777cc21cf267d30727150195282d897dffab`。归档 `SharpLink-5.0-v3.3.0-9f0a777cc2.tar.gz` 的 SHA-256 为 `27cf76c19632d991c92eef928c6833d2269efe2fa96c7b2734ed76b3443e7b03`。解压后校验文件并重算，汇总与报告逐字节相同。220 个进程均正常退出，业务校验错误为零。复核命令退出码为 2。

| 状态 | 格数 | 负载 |
|---|---:|---|
| Passed | 6 | 固定速率大包、两组慢读者、三档空闲连接 |
| Review | 11 | 六组 Unary、两组短输出、两组双工、不限速大包 |
| Unsupported | 10 | v3.3.0 无等价双向、回调或小队列配置，保留候选绝对值 |
| Skipped | 0 | 完整矩阵无遗漏 |

不限速 Unary 并发 128 时，候选每次调用分配约 5119 B，对照约 601 B。1 MiB Echo 首轮双端进程总分配约 7.36 MB/次，对照 2.13 MB/次。待复查的路径包括计时和取消注册、请求与响应复制、发帧和回执对象。固定到达率计时包含调度器等待，不从结果中扣除。新一轮优化必须再与原标签实测。

[PR 临时合并提交的 Linux 实测](measurements/9f0a777c-ci.md)单列 TCP/TLS、QUIC 两种拓扑、丢包、观测开销、发布目录大小和原始工件链接。各组均核对实际提交，不能作为分支头的晋升证据。

## 本轮独立复审

审查者未参与实现。`9f0a777c` 及随后工作树的结论仍为阻断。需用独立对端证明成功流尾具有输出 End 及正确的空业务封装。对端提前结束后应停止上传、保留已确认结果并等生产者真实退出再归还配额。断连完成前应收回暂停读者的窗口。成功回复后的本地容量错误不得重新执行幂等方法。其余待验证项包括 GoAway 的公开语义和连续长稳证据的完整性。

### 审查后的修补和开发验证

| 提交 | 修补范围 | 验证记录 |
|---|---|---|
| `d7a70881` | RFC-530 的附加一小时工件和连续 24 小时检查点绑定到同一次尝试。每轮核对 60 秒负载窗口、45 秒清理上限、双端准入、插件回收、会话和租约 | 31 项定向离线检查通过。10 秒开发探针完成 3 次轮换、429 组双工与回调、6 个会话端退出，未代替正式长稳 |
| `d98a1518` | RFC-518 逐字节、跨段、截断和尾随数据验证，独立进程静态编码与解释器、Emit 互读 | 首次使用通用写入器导致集合编码失败，改用生产包写入器。托管与 NativeAOT 静态子进程各验证 23 组，Emit 定向 4/4 |
| `aa48b5dc` | RFC-522、523 反向上传的物理退出、断连后的显式重挂载、样例客户端局部错误取消与终态清理 | 网关定向通过，Node.js 11/11 及 Python 重入检查通过，外部链路开发检查使用已有 Debug 网关 |
| `55331674`、`daaa65e4` | RFC-507、509、510、511、526、529。保留已确认结果，独立停止上传，验证流尾，借用大载荷缓冲直到物理写入完成，核对压缩修订范围 | 开发过程中 196 项断言通过后仍报告未观察异常。阻止关闭会话继续排队并跟踪取消后的写入结果，严格模式连续三次 196/196。Zstd 在两种载体完成 120 组共 15360 次回显，含正反方向。后续变更须重跑同一套检查 |

### `3a5bdb81` 集成和排空复查

- [远端会话作业](https://github.com/SunSi12138/SharpLink/actions/runs/52992711246/job/164079091611)的完整串行集成 1634/1634 通过，零跳过。新增的严格定向检查捕获了一次未观察的 `ObjectDisposedException`，该工作流判定为失败。两个平台 × 两个 TFM 的 QUIC 及独立包作业通过。
- 本地 Release 网关重新构建后通过 Python 和 Node.js 的 HTTP、WebSocket、stdio 和挂载场景。工程脚本 357/357 通过。121.36 秒本机探针执行两轮完整时间窗，7379 次回调、双工、确认退订，4 个会话端物理退出。按正式检查点规则重算通过，未提供 GitHub 运行或审批凭据。
- 复查确认上一轮流尾、提前终止、成功响应重放和暂停批次的原反例已修复。新增反例涉及跨跳准入细分码重放、GoAway 中途断连、控制回执串用和取消回调抛错。取消竞态的首次异常栈指向会话退出快照中已完成的调用，异步取消的返回任务也必须等待或观察。
- 随后工作树的控制回执核对子操作与事务号。明确的本跳准入拒绝才发送专用标记，回调拒绝及应用细分码不得重放。断连无法替代 Drained，控制和协调请求纳入排空。取消回调修复后单独 Node 严格模式 8 轮各 109/109。最后加入 7 项排空测试后，Node 与网关严格模式共 204/204。Emit 和解释器与独立 NativeAOT 可执行文件互读通过，已加入自动化检查。
- `3a5bdb81` 的同机性能计划仅准备了两端构建，因独立复查发现阻断项，在开始采集前停止。该次不产生任何成绩。

## 逐项跟踪

[逐项测试与证据索引](TEST-EVIDENCE.md)包含 30 份 RFC 的原始要求、测试方法和未证明项。以下清单用于安排复核，不代表整项已经通过。

| RFC | 核查入口 | 仍需验证或补齐 |
|---|---|---|
| 501 | SharpLinkNode | 必需绑定在会话发布和复用时有效，启动各阶段并发停止 |
| 502 | SharpLinkRuntimeContext、NodeV5ModulesTests | 两节点三会话共用 1 MiB 和零留存，超时后的缓冲归还 |
| 503 | NodeRegistry、RpcService | 隐式导入动态组的局部替换，整组写竞争及 AOT 静态路径 |
| 504 | NodeModules | 并发导入共享、依赖修订和最终卸载 |
| 505 | NodeRolloutHealth、PeerCoordination | 同会话定向代次、稳定键和断连后协调结果 |
| 506 | PeerSession、PeerProxy | 排空期间已提交上传，纯出站分配及回调 |
| 507 | ProtocolV4、NodeV5WireTests | 撤回与握手交错，双向关闭边界和独立载荷解码 |
| 508 | PeerPreparation、PeerProxy | 足额准备与慢端点隔离，并发准备和投递集合 |
| 509 | NodeInterceptors、PeerProxy | 拦截器等待覆盖在逻辑期限内，重试目标与代次 |
| 510 | PeerCall | 单槽取消时的在途信用，单向上传结束与取消竞态 |
| 511 | PeerWriter、NodeV5PressureTests | 不可写传输期限、混合帧长度下的调度与字节总账 |
| 512 | Changes、RpcService | 并发修订、结构化失败和超宽限排空 |
| 513 | NodeAdmission、PeerSession | 身份过期释放会话名额，方法级可见性 |
| 514 | NodeAdmission、PeerCall | 多入口配额、缓冲峰值与准入拒绝原因 |
| 515 | NodeTargets | 部分授权、目标撤回后未提交请求、重连与解析器乱序 |
| 516 | NodeHosting | 宿主停止期限、DI 所有权和作用域释放 |
| 517 | GeneratedContractVersion、RpcGeneratedAbi7ProjectionTests | ABI 7 生成物和包外四种方法投影逐项对照 |
| 518 | WireShape、DynamicClientEmitV5Codecs | 静态、解释、Emit 跨进程字节与可移植类型 |
| 519 | PeerSchema、DynamicClient.AotSmoke | 方法投影、目录修订和独立进程无契约 DLL 的动态 AOT |
| 520 | CompositeCodecs | 两个 TFM 的静态互读、冷暖分配与卸载 |
| 521 | DynamicClientEmitV5Streams | Node 各流形态故障重放、回收和尾延迟 |
| 522 | JsonRpcBridgeDispatcher | 协商和授权后的可见方法表，挂载会话撤回 |
| 523 | JsonRpcGatewayTests.V5 | 信用耗尽、反向流和 Python、Node.js 的双工轨迹 |
| 524 | TransportCases | 各载体跨进程、取消与部分写入 |
| 525 | SharpLink.QuicTests | Windows/Linux × .NET 10/11 活连接与包消费，TCP/TLS 和两种父连接的弱网对照 |
| 526 | NodeTelemetry | 物理提交分类、高基数输入和三种观测开销 |
| 527 | package_inventory、verify-v5-consumers | 包身份、独立消费者、三种拓扑裁剪与 AOT、包名可用性 |
| 528 | SharpLinkCliRoundTripTests、SchemaModes | 离线生成、安装的 CLI、跨进程静态调用与中断终态 |
| 529 | PeerCompression | 解压字节在消费前持有，取消和提供者故障回收 |
| 530 | perf/v5、soak、release_promotion | 至少五轮交错实测和原始样本、连续 86400 秒长稳、逐格验证和无发布副作用演练 |

PR 的短探针只能发现启动与回收故障。正式证据需绑定同一候选 SHA 和工作流尝试，连续长稳不得由多次短运行拼接。受保护的 main 专用运行器以及发布环境的审批不在此次草稿的操作范围内。
