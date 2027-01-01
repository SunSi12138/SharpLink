# SharpLink 5.0 同机性能复核

唯一对照是 3.x 最后一个正式版 [v3.3.0](https://github.com/SunSi12138/SharpLink/commit/a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867)，提交 `a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`。工具核对标签解引用、提交和源码版本号。缺少对照对象或两端探针不一致时停止比较，4.x 不纳入任何统计。历史分配预算和单版结构验证分别保存。

## 操作

在空闲的 Linux 机器上准备完整 Git 历史和标签、仓库指定的 SDK、.NET 10 运行时、tar、Python 3.10+。候选为干净的 5.0 检出。先查看计划，再选择实际可用的核心。每次运行使用新目录。

```sh
python3 -B eng/perf/v5/compare.py plan --profile full
taskset -c 0-3 python3 -B eng/perf/v5/compare.py run --profile full --rounds 6 --output artifacts/performance/attempt-1
python3 -B eng/perf/v5/compare.py check --output artifacts/performance/attempt-1
python3 -B -m unittest discover -s eng/tests -p test_v5_performance.py
```

PR 进入待评审状态时自动执行 5 轮 smoke，保留原始样本。普通推送不触发压测。工作流 `performance-evidence.yml` 的 `v5-paired` 模式需设置 5 至 30 轮，建议偶数轮抵消先后顺序影响。保持 `source_sha` 为空。每一轮轮换先后顺序，每个版本独立启动新进程，使用本版构建的两端通过 TCP 回环通信。每次先显式完成绑定，服务端检查每个操作的唯一序号，接收方校验字节或流项次序。任意异常、超时或重复调用都会阻断本次证据采集。原始样本、单调时钟起止值和实际程序集版本保存在 `raw/`，编译命令、DLL 摘要、SDK、CPU、核心集合和运行参数保存在 `manifest.json`。禁止把合成单元测试输入当成实测。

| 档位 | 工作量 |
|---|---|
| smoke | 256 B Echo，并发 8，各 128 次，仅用于检查工具 |
| standard | 并发 1/8/128 的 256 B Echo，16 项输出，128 项双工，1 MiB Echo，慢读者，双向服务、双端同时回调、小发送队列 |
| full | 在 standard 基础上另加 1/1000/10000 条已绑定的空闲连接。先确认文件描述符、端口、内存与时限 |

每个非空闲档位在一个进程内运行两端，各跑固定并发与固定到达率。后者以计划发送时刻计时，饱和后等待时间计入延迟。两端共用同一份 `Workload.cs`，每个版本使用各自发布的构建图。版本差异集中在连接、服务发布与绑定。双向服务、回调和小队列在 3.3.0 没有同等配置，只执行候选，标记 `Unsupported`。双端回调的一个样本包括两个方向各一次外呼及回调。其余 5.0 场景的拨号端显式设置 `OutboundOnly`。

空闲档位用同一 DLL 分别启动监听和拨号进程，避免单进程占用两倍的文件描述符。5.0 由一个 Node 通过 `OpenSessionAsync` 建立全部连接。v3.3.0 每个客户端连接池最多 64 条，因此按此上限分组，尾组只创建剩余连接，启用 `BalancePreparedEndpoints` 对整池预绑定。每个版本均使用一个监听端。连接全部就绪后静置一秒，再采集两端的实际会话数、按引用去重的 Context 数和工作集。从各端就绪工作集扣除其建连前空载工作集，再按实际会话数分摊，分别列出监听端、拨号端和合计。RSS 含运行时和共享页，双进程求和可能重复计算共享页。机器不能承受的档位保留失败或跳过原因。

## 读报告

`summary.json` 保存每轮吞吐、P50/P99/P99.9、CPU 毫秒、进程分配字节、工作集、上下文个数和校验失败数的中位数及范围。连接准备、绑定后第一次调用和预热分别记录。首调和预热均检查结果，不参与正式样本分位数计算。原始延迟单位为 Stopwatch tick，频率见各自收据。配对变化为每轮候选除以对照减一的百分数，再取中位数。吞吐下降超过 5% 或 P99 增长超过 10% 标记 `Review` 并返回 2，须在新目录复跑并调查差异。不能用单次噪声认定回归。缺项、错序、环境不一致、双端版本错误、采样区间重叠、计划到达率计时错误或失败调用返回错误。检查命令重新从原始文件计算，拒绝篡改后的汇总值。

长稳和正确性验收另行执行，不能用短测替代。RC 须在同一进程中连续运行至少 1 小时的 Node 混合负载，每轮完成双向调用、双工校验与退订确认后记录业务窗口。累计业务时间至少 3,600 秒，插件换代、断连、回调排空与资源回收耗时另计。按[发布说明](../../../doc/releasing.md)核对停机后资源、各轮空闲峰值及最后一个未释放对象。另行执行混合压力及独立模块轮换验证，跨租户隔离与部署切换仍需独立举证。未通过的矩阵格不授予发布资格。

```sh
dotnet run -c Release --project eng/soak -- 3600 artifacts/node-1h
SHARPLINK_SOAK_DURATION=60m SHARPLINK_SOAK_REQUIRE_FULL_WORKLOAD=true bash eng/run-release-soak.sh
bash eng/run-generated-abi-dynamic-module-soak.sh
```

### 同一候选的传输对照（RFC-525）

在装有 MsQuic、iproute2、util-linux 的独立 Linux 运行器上，先构建
`test/SharpLink.QuicTests` 的 Release 目标，再运行

```bash
bash eng/perf/v5/run-transports.sh net10.0 "$(git rev-parse HEAD)" results-net10
bash eng/perf/v5/run-transports.sh net11.0 "$(git rev-parse HEAD)" results-net11
```

该组只比较本次 5.0 构建内的三种载体。TCP 连接启用 TLS 1.3，QUIC 的四个会话分别共享一个父连接或各用一个父连接。进程间只传测试根证书的公开部分。握手包括 Node 的身份与能力协商，首调包含首次绑定，稳态窗口在另外 32 次预热后开启。每格发送 512 个 256 字节调用，固定 4 条会话和 8 个并发工作者，逐字节校验回复，服务端逐一核对执行次数。每种链路交错测五轮。

脚本仅用 sudo 建立临时网络命名空间、启用其中的回环接口和设置 qdisc，并在启动驱动和端点前降权。两端在该命名空间内分别运行，报文每个方向各经过一次回环出口。基准回环无附加损伤，弱网出口每个方向附加 10 ms 延迟和 0.5% 随机丢包。每种载体分别保留 `tc -s` 的全程丢包数（`kernelDrops`）和从预热结束到两端测量完成的丢包数（`steadyKernelDrops`）。弱网下任一载体五轮全程合计未观察到丢包即拒收。主机网络配置不变，命名空间随进程退出销毁。

每轮在测量前后核对两端会话数和 QUIC 父连接数。保留握手、首调、稳态、双端发送队列和服务端准入队列的原始微秒样本，以及进程 CPU 时间和窗口结束时 RSS。汇总给出吞吐、错误率、P99 和各轮中位数、极差边界。进程异常退出、超时、漏调、重复、错误回复和载体数量不符都会中止试验。失败收据不得计入成功样本。Linux 跑弱网，Windows 的实连接和独立实包验证另列。此组不进入跨版本变化率。

### 观测开销

在干净的候选检出中运行下列命令。

```bash
python3 -B -m unittest discover -s eng/tests -p test_v5_telemetry.py
dotnet run --project eng/perf/v5/telemetry -c Release -- --test-observer-guard
dotnet run --project eng/perf/v5/telemetry -c Release --no-build -- telemetry.json
python3 -B eng/perf/v5/telemetry/replay.py telemetry.json --sha "$(git rev-parse HEAD)"
```

独立的 RFC-526 探针每组新建并准备一条 TCP 回环会话，双端物理清理完成后再启动下一组。五轮中轮换关闭监听器、仅 Meter、Meter 加全部活动采样的顺序。每组预热 1024 次，以 8 个并发者校验 8192 次 Echo。吞吐和进程分配取测量区间，逻辑调用、物理尝试、活动和在途租约数量也核对预热部分。任一结果错误、重复记录或租约未归零均以非零状态退出。探针通过只枚举、不启用测量的临时监听器取得节点的七种指标。安装本行监听器前、预热前、计时前、排空后和卸载后，分别核对实际启用的指标数和 ActivitySource 的监听状态。负例在单独进程注入背景指标和活动监听器，确认关闭模式及仅 Meter 模式会拒绝干扰。检查点无法排除两次检查之间短暂挂接又退出的监听器，测量仍须使用独立进程。

CI 核对探针与节点程序集的源码提交、检出提交和工作流 SHA，并在归档前根据原始时钟、进程分配读数与计数重算每行和五轮中位数。`v5-integration-results` 工件内的 `telemetry.json` 与 `telemetry-replay.json` 通过原始文件 SHA-256 关联。重新验收时应从受信任的工作流取得完整检出提交，重新运行脚本并核对输出。旧工件仅可附加 `--historical` 核对历史计数及派生值，缺少实际监听状态，不能用于候选验收。

Nightly 和 Release Gate 的 Linux 桌面作业在同一次 Release 构建后执行 `bash eng/perf/v5/telemetry/run.sh artifacts/telemetry`。工件 `telemetry-Linux-<运行编号>-<尝试次数>` 保存原始记录与重算结果。晋升复核从选定验证运行下载这两份文件，核对提交、运行编号、尝试次数和作业步骤时间，重新计算 15 行并比较归档摘要。脱机记录的运行编号和尝试次数为空，只供本地检查。

本探针只刻画同一候选在三种观测模式下的成本。跨版本验收只使用本页的 v3.3.0 同机交错矩阵。

### 双向压缩

在干净的候选检出中运行下列命令。

```bash
python3 -B -m unittest discover -s eng/tests -p test_v5_compression.py
sha="$(git rev-parse HEAD)"
GITHUB_SHA="$sha" dotnet run --project eng/perf/v5/compression -c Release -- compression.json
python3 -B eng/perf/v5/compression/replay.py compression.json --sha "$sha"
```

RFC-529 探针使用真实 Zstd 提供程序，分别在 TCP 回环和命名管道上对调发起方。每个方向轮换原始发送、只压请求、只压响应、双向压缩、随机输入和阈值以下的小载荷。原始发送组仍在同一条已协商的会话上。每组先预热 16 次，再执行 128 次串行 Echo，重复五轮。

探针分别统计双端 PipeWriter 接收的协议字节，包含帧头，不含底层 TCP、IP 或管道开销。CPU 和分配包含同一进程的两端，延迟包含逐字节核对。输出保留每轮全部延迟样本、压缩方向和字节数。任何回显不一致、计数与线长不符或残留解码占用都会失败。此探针只验证同一候选内的方向性行为，不参与跨版本汇总。

V5 会话作业核对检出提交与工作流 SHA，将 `compression.json` 和带原始文件 SHA-256 的 `compression-replay.json` 一起保存至 `v5-integration-results`。复核下载的工件时，给 `--sha` 传入受信任的实际检出提交全长 SHA（PR 作业通常是临时合并提交）。脚本逐行核对 120 行的轮换顺序、回显验证次数、两端编码次数及协议字节与载荷字节的大小关系，从每行 128 个有序样本重算 P50、P99 和最大值，分别取 24 组的五轮中位数。CPU、分配和协议字节均为单轮总量。回显内容和解码预算归零由探针现场断言，归档文件无法独立重放这两项。

### 同批候选包的压缩与部署测量

Release Gate 的 `v5-package-measurements` 在 Linux x64 分开运行 net10.0 和 net11.0。两格都按 `pack` 输出的工件 ID 下载同一批库和符号。采集入口是 [release_measurements.py](../../release_measurements.py)，只在验证阶段执行。它核验检出 SHA、包的版本与仓库提交，在临时目录和隔离 NuGet 缓存中还原消费者，核对实际还原图和包内容，测量结束后重新检查全部库和符号的摘要。产品不再编译或打包。

每个 `measurements-<TFM>-<运行编号>-<尝试次数>` 工件包含三份文件。

- `compression.json` 保存上述 120 行原始样本。应用直接引用同批 `SharpLink.Core` 和 `SharpLink.Compression.Zstd`，另记录实际加载的 Server、Zstd 程序集的提交与 SHA-256。晋升时直接读取冻结包中对应 TFM 的 DLL 复核。单独查看压缩样本可用 `python3 -B eng/perf/v5/compression/replay.py compression.json --framework net11.0 --sha "$sha"`，.NET 10 使用 `--framework net10.0`。
- `footprint.json` 保存只引用 `SharpLink.Core` 的纯出站、纯入站和双向消费者在未裁剪自包含及 NativeAOT 下的依赖图、可执行文件摘要和逐文件大小，排除调试符号。未裁剪应用还记录 `Consumer.dll` 和各个 SharpLink DLL 的 SHA-256，逐个核对相应 TFM 的库文件大小和摘要。三种角色可共享相同的未裁剪启动程序，回放按 `Consumer.dll` 或 NativeAOT 可执行文件的摘要区分角色。每种发布方式各启动一对出站与入站进程，再启动一对双向进程。记录建立会话后的首次 TCP 调用时间和两端工作集，后一组的首次调用包括一次回调。单次工作集读数不代表峰值。
- `replay.json` 含两份原始文件的 SHA-256、压缩统计量、逐应用部署字节合计、首次调用与工作集读数，以及完整库包和符号包摘要。晋升按已核验的冻结清单复算，要求两个探针的运行编号、尝试次数和时间窗都匹配各自的成功步骤。文件清单可以复算体积，进程读数和现场断言只能核对原始记录，不能在晋升时重新运行消费者。

离线负例使用合成样本，运行 `python3 -B -m unittest eng.tests.test_v5_compression eng.tests.test_release_measurements`。这些样本、旧版缺少来源字段的压缩记录和 PR 会话作业的工件都不能替代标签验证工件。这两项诊断不参与 v3.3.0 的跨版本对比。
