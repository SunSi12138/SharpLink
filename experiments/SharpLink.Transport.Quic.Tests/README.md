# QUIC 与 TCP/TLS 1.3 的双向弱网对照

`run-netem.py` 仅用于独立、临时的 Ubuntu runner。它对同一构建的双进程 [SharpLink 实验探针](../SharpLink.Transport.Quic/README.md) 运行固定并发混合负载。正式统计按 Unary、双 Named 输入和 Duplex 分开，计量单位为微秒。

会话内优先级四流使用 `--scenario lanes`，另有[独立回环试验与双进程对照](../SharpLink.Transport.Quic/README.md#四流实验)。本脚本的 `mapping` 在多个会话间分派 RPC，无法验证同一会话内的跨流提交顺序。

## 环境与运行

需要普通 runner 用户、非交互式 `sudo -n`、Python 3.10+ 标准库、`iproute2`、`ethtool`、`util-linux`（`setpriv`）、`coreutils`、启用 netns、veth 和 `sch_netem` 的 Linux 内核，以及 PATH 中的 `dotnet`、目标运行时和系统 `libmsquic`。使用支持网络命名空间的虚拟机。脚本拒绝以 root 运行，也不会尝试安装软件、提权修改系统策略或加载内核模块。

使用仓库指定的 SDK 构建探针。这里给出默认输出目录的例子，使用自定义构建布局时请把 `--dll` 指向实际产物。

```bash
project=experiments/SharpLink.Transport.Quic.Tests
dotnet build "$project/SharpLink.Transport.Quic.Tests.csproj" -c Release
dll="$project/bin/Release/net10.0/SharpLink.Transport.Quic.Tests.dll"
python3 "$project/run-netem.py" --dll "$dll" --mode smoke --output artifacts/quic-smoke-10
python3 "$project/run-netem.py" --dll "$dll" --mode p99 --output artifacts/quic-p99-10 \
    --rounds 3 --count 3000 --warmup 30 --sessions 3 --concurrency 16 \
    --delay-ms 20 --loss-pct 0.1 --timeout-seconds 180
```

对 `net11.0` 重复时请指定另一组新目录。输出路径必须尚不存在。默认场景每轮在全新网络中分别运行两种传输，奇数轮先 TCP、偶数轮先 QUIC。每次都从生成证书、启动新服务端开始，客户端完成后通过 stdin EOF 触发服务端排空。服务端启动限制 30 秒，排空限制 15 秒。客户端进程超时时间独立于 RPC 期限。

| 参数 | smoke 默认值 | p99 默认值 | 含义 |
|---|---:|---:|---|
| `--rounds` | 1 | 3 | 1–20 轮，每轮各一次 TCP 和 QUIC |
| `--count` | 24 | 3000 | 每传输每轮的测量 RPC 总数，须为 3 的倍数，正式模式至少 300，最多 1,000,000 |
| `--warmup` | 3 | 30 | 每次运行另有一次首调，之后串行预热 0–10,000 次 |
| `--sessions` | 3 | 3 | 1–64 个固定 SharpLink 会话，TCP 使用相同数量的 TLS 连接，默认 QUIC 复用一个父连接，独占对照使用等量物理连接 |
| `--concurrency` | 6 | 16 | 并发和测量总数均须至少等于会话数，并发上限 1024 |
| `--delay-ms` | 20 | 20 | 两端各自出口增加 1–250 毫秒固定延迟，默认额外 RTT 约 40 毫秒 |
| `--loss-pct` | 0.1 | 0.1 | 每方向独立随机丢包百分比，0.01–1。仅 `batching` 固定为 0 并禁用种子 |
| `--timeout-seconds` | 180 | 180 | 每个客户端 10–1800 秒 |
| `--seed` | 7331 | 7331 | 取值 1–2147483598。轮次 r 的两个方向分别使用 seed + 2(r−1) 和 seed + 2(r−1) + 1，同轮两种传输复用方向种子。内核与 tc 必须支持设置并读回 netem seed |

## 同一会话的优先级四流对照

GitHub Actions 的 **Performance Matrix Smoke** 可手动选 `mode=quic-lanes`，`source_sha` 留空。工作流在 Ubuntu 上对 .NET 10 和 11 执行原 `smoke` 与独立 `lanes-smoke`，再用 .NET 10 做以下弱网对照。

- `repetitions=1` 验证一次三会话、六并发、24 次混合调用，保留结果，不计算正式 P99 比值。
- `repetitions=2`、`4` 或 `6` 分别在并发 16 和 64 下执行指定轮数，每组固定 3 会话、30 次预热和 3000 次混合调用，两个方向各加 20 ms 延时和 0.1% 随机丢包。
- `quic-split` 和 `quic-lanes` 使用同一构建，每个会话独占一条物理连接。奇数轮先单流，偶数轮先四流。正式测量要求偶数轮。脚本核对两端的会话覆盖与父连接分布、客户端开流数、四流各方向实际收发的批次、应用认证、服务端业务记录、二进制摘要及 TLS 套件。客户端各会话的 `laneBatches` 包含握手、首调与预热。
- `summary.json` 的 `comparisons["quic-lanes/quic-split"]` 给出同轮四流除以单流的比值与跨轮中位数，覆盖吞吐、CPU、托管分配、建连、准备、首调及三类操作的 P99。保留两组原始指标，结合 `receiveBufferOverflows` 分析本机丢包。全局有序读和串行提交会限制性能收益。

在上述独立 runner 中也可以手动执行。对照脚本复用相同的凭据管道和网络配置。首行仅离线校验结果规则。

```bash
python3 -B "$project/test_quic_lanes.py"
python3 -B "$project/run-netem.py" --dll "$dll" --scenario lanes --mode smoke \
    --output artifacts/quic-lanes-smoke
python3 -B "$project/run-netem.py" --dll "$dll" --scenario lanes --mode p99 --rounds 4 \
    --sessions 3 --concurrency 16 --output artifacts/quic-lanes-16
```

## 区分连接共享、CPU 和链路卸载

默认 `--scenario paired` 保留弱网对照。`workers` 和 `cohort` 支持 2–64 个会话，其余控制场景的 `--sessions` 取值为 2–16。`mapping` 和 `shards` 固定为 3，`dedicated`、`density`、`initial`、`openings` 和 `batching` 固定为 8，`fanout` 仅用它指定中间组。在 `connections` 中，三种传输共用相同的连接池上限、准备策略、认证与业务负载。建议 `--rounds 6`，每两轮反向，六轮覆盖三种传输的全部顺序。

- `--scenario connections` 在逐包弱网下比较 TCP+TLS、多个会话共享一条 QUIC、每个会话独占一条 QUIC。对独占组，客户端和服务端均须观测到每会话不同的父连接，首个双向流号均为 0。比较两组 QUIC 可评估共享连接、流调度和拥塞控制的合并影响。
- `--scenario windows` 使用同一条 QUIC 父连接。在两端同时配置初始接收窗口，依次对照 16 MiB 连接与 64 KiB 双向流、只把双向流放大到 1 MiB、只把连接放大到 64 MiB。每轮轮换顺序。GitHub 工作流 `quic-windows` 固定 3 个会话并分别测并发 16、64。初始大小及随后发生的自动调节是两个概念。改变初始值的对照不能直接证明发生了流控阻塞。
- `--scenario offloads` 不注入延迟或丢包。每种传输在相邻两次运行中分别关闭和打开 TSO、GSO、GRO 和 UDP 分段，下一轮交换开关顺序。核验每项开关及队列丢弃、UDP 接收和发送错误。这里测量虚拟网卡的分段和合并能力。标志可用不保证每个包都走卸载，不能推断物理网卡加密卸载或 CPU 指令利用率。开启分段后队列计数单位可能变化，不以计数差异推断线速包数。
- GitHub 工作流 `quic-controls` 固定 3 个会话，在并发 16 和 64 下分别进行弱网对照，随后使用并发 64 做压力对照（预热 1,500 次、测量 12,000 次），以及并发 4 做低负载开关对照（预热 600 次、测量 6,000 次）。各轮在同一台 runner 上顺序执行，独立记录结果，避免把无损链路和弱网结果混合。
- `cpu` 记录两端进程的用户态和内核态时间及各自测量区间。客户端从并发调用开始到收齐结果，服务端从开始处理首个计量请求到最后一个处理程序完成。两端 CPU 时间相加后除以计量 RPC 数，含进程内其他线程，未覆盖所有内核网络线程。每会话的 `cipherSuites` 来自真实握手。CPU 能力及选择的算法无法证明实际执行了哪种指令。
- `network` 包含每个命名空间的内核 TCP 重传段、UDP 发送与缓冲错误等增量。链路计数从建连到关停。QUIC 在 UDP 之上自行恢复丢失帧，内核 UDP 计数和模拟丢包数均不能替代 QUIC 重传量。控制场景按轮保存吞吐、CPU 及各类 P99 的配对比值，比较名以分子/分母表示。

压力对照显式启用 `--measure-pressure`。若接收方来不及取走 UDP 数据，`receiveBufferOverflows` 会逐轮、逐组记录接收缓冲区溢出，压力结果包含内核丢弃和恢复开销。此模式仍要求队列和设备零丢弃、UDP 发送缓冲零错误，接收错误必须能由接收缓冲溢出逐项解释。低负载对照不启用这个参数，溢出即失败。两类测量不合并，压力对照不能当作无损开关结果。

## 计量来源

双进程脚本在计量起止处读取进程的托管分配和 CPU 时间。分配值包含业务、测试记录、协议、托管传输和进程中的其他任务。QUIC 组还通过 [MsQuic v2 公开计数器](https://github.com/microsoft/msquic/blob/v2.6.5/src/inc/msquic.h#L638-L673) 记录同进程疑似丢失包、UDP 数据报、接收事件、发送 API 调用、应用字节及入队的连接操作数。每个进程仅运行一组传输，计数器读数取负载前后差值。发送 API 调用量与内核系统调用数分开解释，疑似丢失也可能包含后续证实的乱序。

计数直接从 Linux 的 `libmsquic.so.2` 读取。脚本只在 QUIC 探针进程启用该项，默认的独立传输库、交互命令与 TCP 组不读取原生计数器。脚本会核验双方的窗口设置、计数和会话覆盖。

## 网络边界与清理

- 每次只创建两个随机命名的网络命名空间。在服务端空间内创建一对 veth，另一端直接放入客户端空间。仅为各自的 `lo` 和 `rpc0` 配置状态，地址为 `192.0.2.1/30` 和 `192.0.2.2/30`，MTU 1500。没有主机侧网卡、默认路由、桥接、防火墙或 sysctl 修改。
- 弱网模式仅在两个临时 veth 上关闭并逐项核验 TSO、GSO、GRO 和 `tx-udp-segmentation`，安装相同参数的出口 netem，队列上限 10,000 个包。每次保存运行前后双向 `tc -s` 队列统计和 `ip -j -s link` 的出口计数器，汇总中的 `linkTx` 单独列出每方向的字节、包、丢弃与错误增量。两方向都需要链路发送量大于零且没有设备丢弃或错误。弱网正式模式两个方向都要有丢包计数增量。计数覆盖建连到排空，包含控制流量和队列丢弃。短 smoke 只要求双向确有流量且配置生效。
- 在进入命名空间后，`setpriv` 清空附加组、移除能力边界、启用 `no_new_privs`、恢复 runner 的 UID/GID，再以精简环境启动两个 .NET 进程。测试 CA 的公有证书仅写入单独的私有临时目录，私钥留在服务端进程中。请只归档 `--output` 指定的目录。
- 两组均在 TLS 1.3 上启用 SharpLink 应用认证。脚本为每轮的每对进程独立生成 32 字节随机凭据，经各自的匿名 stdin 管道发送。凭据与网络种子独立，不经过命令行、环境变量、文件或结果。客户端在每个会话握手中提交凭据，服务端启用 `RequireAuthentication` 并做固定时间比较。每个回复都核验认证身份，脚本要求结果中的 `authenticated` 为真。
- 中断、超时或错误时，先停止子进程，再逆序删除本次成功创建的命名空间。强制中止只向反复核对过命名空间归属的进程发送信号。清理错误导致整轮失败。SIGKILL 或机器断电不能靠进程内清理处理，因此限定一次性 runner。

## 结果与边界

- 可在仓库根目录执行 `python3 -B experiments/SharpLink.Transport.Quic.Tests/test_netem.py` 离线检查结果校验逻辑。
- `manifest.json`（`lanes` 为 schema 14，另含 `quic_lanes.py` 摘要，`batching` 为 schema 13，另含 `quic_batching.py` 摘要，其余为 schema 12）保留生效参数、传输顺序、系统与工具版本、脚本和程序集 SHA-256。丢包种子在运行前后均从队列读回核对。即使使用相同种子，TCP 和 QUIC 的分包也可能不同。
- `summary.json` 包含各次运行统计。仅 `status=passed` 且退出码为 0 时有效。任一 RPC 错误、超时、平台不支持、拓扑不符、实测未覆盖全部会话或环境配置失败都会中止，保留已写入的证据。失败轮次可查 `round-*/client.stderr`、`server.stderr` 和 stdout。
- 每个 `round-*` 子目录包含探针原始 JSON、按类型分开的操作序号与延迟、建连及首调时间、每个服务端会话成功数、网络配置与计数器、清理记录。逐项验证操作顺序和样本总数。共享 QUIC 组额外核对两端各一个父连接且流 ID 集合完全相同。
- 服务端在 `server.stdout` 最后一行独立记录首调（ID −1）、预热（从 −2 递减）和测量（从 0 递增）的完成记录。两种传输都在处理方法中登记 ID、方法、会话和实际消息条数。登记开销计入延迟，报告序列化在关停后执行。脚本逐项核验全部 ID、方法和流长度，并把测量阶段的每条记录与客户端 `serverSessionIds` 及会话合计交叉核对。
- `server` 汇总包括重复 ID、关停后新调用、关停开始与结束时在执行的调用、未正常完成的处理程序和运行时强制停止的调用数。这些计数中任一非零即判失败。旧版探针缺少服务端记录和 UDP 分段卸载核验，比较时需用新版重新采样两种传输。
- smoke 只用于流程验证，汇总只列中位数。正式模式每轮按类型从原始成功延迟取最近秩 P50/P95/P99，默认每项每轮 1000 条样本。`perRoundP99` 对比当轮 P99，`medianPairedP99Ratio` 是各轮 QUIC/TCP 比值的中位数。报告时同时列样本量、各轮结果和失败信息，小样本的尾延迟不稳定。
- 请求按固定并发闭环发出，不包含开放式到达率下的排队等待。统计覆盖应用序列化、服务端验证、调度和网络。未施加带宽上限，不能据此承诺其他网络的 P99 或 0-RTT 性能。

### 诊断长时间停顿

同机网络命名空间共享单调时钟。客户端通过调用编号记录 `started`、`finished`、`failures`，服务端在方法入口及完成时记录同名时间戳。两端用 `clockHz` 换算。用成功或失败的调用编号关联服务端会话，可区分进入方法前、执行业务和业务完成后等待的时间。跨机器测量不能直接相减。

每个调用保持 15 秒期限。失败调用不填入延迟样本。遇到有完整时间线的 RPC 失败，脚本保留原始记录、完成其余独立对照并以 85 退出，该组不计算比值。工作流仍报告失败。配置、进程异常退出、数据校验或资源回收错误会立即中止。

### 在同一运行器比较两次构建

选择工作流的 `quic-compare`，填写基线 `source_sha`（只允许 v3.3.0 固定提交 `a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`）及 2、4 或 6 轮。两次构建均须提供相同工作负载、时钟和服务端收据格式。脚本用 `--scenario builds --baseline-dll <基线探针>` 为每种连接方式分别配对，交替基线与候选的顺序。在同机两端使用同一构建，每轮重新启动，核对密码套件并输出两组二进制摘要。

弱网并发为 16 和 64。另用 `--clean-link` 在无注入的链路上对照并发 4 与 64，仅并发 64 显式测量接收队列溢出。所有组均关闭虚拟接口卸载。汇总比值均为同轮候选除以基线，包括两端进程合计的 CPU 和分配。测量覆盖协议、应用代码和探针自身。

### 对照两次构建的多会话准备和选路

`quic-cohort` 工作流采用与 `quic-compare` 相同的基线规则，运行 `--scenario cohort`。每组使用一个客户端、一条物理 QUIC 连接和相同的动态选路。对照并发 16、64，每档准备 3 个会话或与并发数相同的会话。两个构建各执行一次首调，均跳过额外的串行预热，避免预热覆盖的会话数量不同。正式样本包含首次使用流式方法的成本。

单独报告 `prepareUs` 和同轮准备时间比值 `preparation`。准备阶段不计入业务吞吐和延迟。根据 `pool` 中的会话使用情况判断调用是否集中在少量流上。每轮反转执行顺序，固定协议参数与丢包种子。

### 对照两次构建的独占 QUIC 连接

选择 `quic-dedicated`，将 `source_sha` 设为v3.3.0 的固定提交 SHA，`repetitions` 设为 2、4、6 或 8。每档并发（16、64）独立交替执行基线和候选，奇数轮基线先行，偶数轮候选先行。同轮两次构建复用方向种子，双向各延迟 20 ms、丢包 0.1%。

直接调用脚本时使用 `--mode p99 --scenario dedicated --baseline-dll <基线探针> --rounds 4 --concurrency 16`，另用新目录测并发 64。两版普通客户端均须沿用连接池默认的串行建连（`MaxConcurrentInitialConnections=1`）。一个动态选路客户端使用 `quic-split`，两端分别核验 8 个会话各占一条物理连接，流号均为 0。完成首调和 30 次串行预热后测量 3000 次混合调用。每档的 `summary.json` 以 `quic-split:head/quic-split:base` 汇总同轮比值。

### 隔离会话内的排队

`--scenario mapping` 的 `balanced` 组沿用单客户端、三会话的动态负载均衡。两个固定映射组各有三个单会话客户端，共用同一 QUIC 工厂。固定映射中每组三个调用均有一次 Unary、Named 和 Duplex，且各会话承载一次调用。`striped` 每组三次循环分配方法，`isolated` 每个会话只服务一种方法。每轮轮换方法的起始位置，同时比较一条物理连接和三条物理连接。脚本按调用编号和服务端记录复核会话映射。工作流 `quic-mapping` 可用一轮做运行检查，六轮覆盖所有起始位置和正反顺序。

比较 `isolated` 与 `striped` 时，两组都使用固定映射。`striped` 与 `balanced` 的差异同时包含客户端实例数和分配策略。对照可评估同一有序字节流上混合短调用与长流的代价。按方法隔离会改变各会话的字节负载，仍有同类调用共享同一条流。

仅该场景会在两个端点记录每条流的读取等待、读取缓冲借用、读间隔、刷新等待和刷新间隔。每类保留流整个生命周期中最长的八个观测、累计耗时与字节进度，包括准备和预热阶段。借助同机单调时钟和本端会话标识符关联业务时间线，分析正式调用时需要先筛选相交的区间。短暂停顿可能未被保留。写入返回只表示本地提交成功，读端按 `AdvanceTo` 消费的字节累计，两端的进度差可能包含应用缓冲，不能据此推算在途数据包或拥塞窗口。观测器不采集载荷，三个组内均有额外开销。

### 同一物理连接上的会话数

`--scenario fanout` 保持一个客户端和一条物理 QUIC 连接，沿用准备后的动态选路，轮换比较一个会话（`single`）、`--sessions` 指定的中间规模（`pool`）和与并发数相同的会话数（`wide`）。工作流 `quic-fanout` 使用 3 个中间会话，在 16 和 64 并发下分别运行，每组预热次数均为并发的三倍。六轮覆盖所有顺序。

按服务端实际会话编号对客户端调用区间分组。`pool.peakCallsPerSession` 为单会话同时在途调用的最大值，`pool.overlappingStarts` 记录开始时该会话还有其他调用的次数。这些区间包括客户端本地处理和排队。会话数等于并发数也不保证每个调用独占一条流。连接和 Prepare 时间单独记录，吞吐与延迟仅覆盖预热后阶段。

串行预热可能反复命中同一会话。`server.warmupPerSession` 记录各会话实际收到的预热调用，排除首调，没有命中的会话不列出。弱网对照也会核对两端 UDP 错误。发送失败或无法由接收缓冲溢出解释的接收错误会使当组失败。解读结果时需将 `receiveBufferOverflows` 与注入的丢包分开。

### 在多个物理 QUIC 连接间分配会话

`--scenario shards` 用同一份探针、一个客户端和一个启用动态负载均衡的代理，对照四种会话池。每次运行固定并发数 `c` 为 16 或 64。使用 `--mode p99`，每组先准备全部会话并执行一次首调，随后直接测量 3000 次混合调用，每种方法各 1000 次。该场景默认运行 4 轮，也可指定 8 轮。每四轮中，每组在各位置各出现一次，每种有序的相邻组合各出现一次。

| `arm` | 会话数 | 物理连接数 |
|---|---:|---:|
| `quic:split` | 3 | 3 |
| `quic:shared` | c | 1 |
| `quic:three` | c | 3 |
| `quic:eight` | c | 8 |

```bash
python3 "$project/run-netem.py" --dll "$dll" --mode p99 --scenario shards \
    --rounds 4 --sessions 3 --concurrency 16 --count 3000 --warmup 0 \
    --output artifacts/quic-shards-c16
```

四组的 `transport` 均为 `quic`。`--sessions 3` 指定 `split` 的会话数，其他三组由并发数决定。脚本仅向客户端传入 `SHARPLINK_QUIC_PARENTS`，限定为表中的组合。未设置时沿用原有传输规则。用 `physicalConnections`、`dialAttempts` 和 `streamsOpened` 核对物理连接数、会话拨号次数和开流数，禁止重拨。两端独立生成父连接 GUID，按各自 GUID 分组。若会话数除以连接数得到商 q、余数 r，则恰有 r 组承载 q+1 条流，其余组承载 q 条流。每组流号必须从 0 起以 4 递增且无缺漏或重复。计量调用须覆盖全部会话，服务端按调用编号复核会话和方法。

`summary.json` 的 `comparisons` 提供同轮比值 `ratios` 及各轮比值的中位数 `median`。`quic:three/quic:split` 固定三条物理连接，观察增加会话的影响。`quic:three/quic:shared` 和 `quic:eight/quic:three` 固定会话数，比较物理连接数。`quic:eight/quic:split` 同时改变两者。指标包括吞吐 `throughput`、两端每次 RPC 合计 CPU 时间 `cpu` 与托管分配字节数 `allocated`、独立准备时间 `preparation` 及 `unaryP99`、`namedP99`、`duplexP99`。各组还保留 `pool` 中的会话数与在途调用重叠情况。

### 固定八条物理连接，比较会话密度

手动选择 `quic-density`，将 `repetitions` 设为 8，留空 `source_sha`。每个并发档独立跑两个四轮平衡拉丁方。各组使用同一构建、一个动态负载均衡客户端和同轮相同的双向弱网种子。准备所有会话并首调一次后，直接测量 3000 次混合调用。

| 并发 | TCP/TLS 1.3 会话 | QUIC 会话 |
|---:|---:|---:|
| 16 | 8 | 8、12、16 |
| 64 | 8 | 8、16、64 |

会话数不超过并发数，以便覆盖整个池。12 个会话分布在八条连接上，其中四条各承载两条流，另四条各承载一条流。其余组均分。

```bash
for c in 16 64; do
    python3 "$project/run-netem.py" --dll "$dll" --mode p99 --scenario density \
        --concurrency "$c" --output "artifacts/quic-density-$c"
done
```

`quic:8/tcp:8` 对齐连接数和会话数，其余比值两两比较同档 QUIC 会话数。每档要求所有轮次使用相同的 TLS 1.3 套件。TCP 两端各有八个独立会话，QUIC 两端按父连接逐条校验流号。服务端计量收据必须覆盖全部会话。`connectUs`（含握手）、`prepareUs` 和 `firstCallUs` 的同轮比值分别为 `connect`、`preparation` 和 `firstCall`，这三段均不计入吞吐。

### 固定拓扑，比较初始建连并行度

手动选择 `quic-initial`，将 `repetitions` 设为 8，留空 `source_sha`。每轮在同一构建上依次运行四对新进程，每对只改变单个固定连接池的 `MaxConcurrentInitialConnections`，分别设为 1 和 8。探针仅向客户端传递 `SHARPLINK_QUIC_INITIAL`。每个客户端使用一个动态负载均衡代理，固定并发 64，双向各延迟 20 ms、各丢包 0.1%。

```bash
python3 "$project/run-netem.py" --dll "$dll" --mode p99 --scenario initial \
    --output artifacts/quic-initial-64
```

组名依次列出传输、会话数、物理连接数、初始建连并行上限。四种拓扑为 `quic:64:8`、`quic:64:1`、`quic:8:8` 和 `tcp:8:8`。每轮内同一拓扑的两组相邻，复用相同的方向种子。每四轮轮换拓扑顺序，后四轮对调每对的先后，八组在每个位置各运行一次。要求所有运行使用同一探针、运行时和 TLS 1.3 套件，核验双端会话、物理连接及各 QUIC 父连接的流号。

主指标 `connectUs` 从客户端调用建连开始，到所有会话完成传输和 SharpLink 认证握手并核验就绪为止，包含首次执行相关代码的成本。客户端构造、证书生成和进程启动在计时前完成。`raw.json` 中的 `initial.readyBeforeDial` 记录每次进入传输工厂时已经就绪的会话数。下一批开始前上一批必须全部就绪。用累计拨号数减去当时就绪数得到在途建连数，峰值记为 `peakInitialConnections`。串行组须为 1，八并行组须在 2–8 之间，允许同批较快的握手提前完成。

脚本用单调时钟复核建连、准备、一次 Unary 首调和混跑的独立区间。首调后直接测量 3000 次混合调用，各方法 1000 次，计量调用必须覆盖全部会话。每对比值均为同轮八并行组除以串行组，`connect`、`preparation`、`firstCall` 分开报告。吞吐、两端 CPU、分配及各方法 P99 只使用混跑窗口，包含首次使用流式方法的成本。

### 固定八并行建连，对照两次构建

在 `quic-initial` 中填写 `source_sha` 即可切换为跨版本对照。基线须为 v3.3.0 的固定提交 SHA，候选为 5.0。探针形态不一致时标为不支持，不替换基线。`repetitions` 仍为 8。工作流以两次构建各自的探针和依赖运行 `--scenario openings --baseline-dll <基线探针>`，输出到 `openings-64`。留空 `source_sha` 时沿用上面的单版本对照。

两版都固定 8 条 QUIC 物理连接、初始建连并行上限 8 和业务并发 64，仅测 `quic:8:8:8` 和 `quic:64:8:8`。双向各延迟 20 ms、丢包 0.1%，首调后不预热，直接测量 3000 次混合调用。每轮同一拓扑的 `:base` 和 `:head` 相邻并复用方向种子，逐轮对调两版先后，每两轮交换拓扑顺序。四组在每个位置各运行两次。比值按拓扑和轮次取候选除以基线。两版均核验建连批次、分段时钟和混跑收据，每组开始前和结束后按版本核验探针路径及同目录的全部 `SharpLink*.dll` 摘要。清单的 `identicalBinaries` 表示两版这些文件是否全部相同。

`raw.json` 的 `initial.openings` 按物理槽记录发起建连时的处理器采样，以及 `QuicConnection.ConnectAsync` 调用前和返回后的时间戳。旧基线允许缺失。`peakPhysicalOpens` 统计这段时间内同时进行的物理建连数峰值，按左闭右开区间计算。该值不得超过首次填满物理槽位期间的在途拨号峰值，后续批次只在已有连接上开流。这些诊断不参与计分。处理器采样无法确定 MsQuic 工作线程分配。

### 对照客户端自然合批与虚拟接口卸载

手动选择 `quic-batching`，设 `repetitions=8`，留空 `source_sha`。每轮交叉比较客户端 Balanced（16 KiB）和 Throughput（64 KiB）两种合批阈值，以及两端 veth 的 TSO、GSO、GRO 和 UDP 分段全部关闭或全部开启。四组每四轮在每个位置各出现一次，每组也各紧接其他三组一次。

```bash
python3 -B "$project/run-netem.py" --dll "$dll" --mode p99 --scenario batching \
    --output artifacts/quic-batching-64
```

四组均使用同一构建和服务端设置。单个客户端串行建好 8 条 QUIC 连接，每条承载 1 个会话。一次 Unary 首调和 30 次串行预热后，以并发 64 动态选路，三类 RPC 各测 1000 次。客户端显式固定发送队列 8 MiB 和连接池上下限 8，队列排空即提交，无定时等待。计量结束后回读的 `raw.json` 中，`initial.batching` 记录实际配置档、刷新策略及诊断配置。验证阈值、零等待、初始代次及各组诊断配置一致性。

两个方向各延迟 20 ms，不注入随机丢包。前后均核对队列参数和卸载开关。比值为同一开关下 Throughput / Balanced，或同一配置档下开启 / 关闭。每端 CPU 和 MsQuic 计数覆盖混跑窗口，队列、设备和 UDP 计数包含建连、预热及关停。卸载可改变计数粒度，不能据此推断线上包数或实际合批次数。

队列和设备丢弃、UDP 发送错误及无法由接收缓冲溢出解释的 UDP 接收错误均导致失败。每对的 `ratios` 和 `median` 保留全部八轮，包括发生接收缓冲溢出的轮次。`zeroOverflowPairs` 单列双方均未溢出的轮号、比值及中位数，没有合格轮次时中位数为 null。该子集可能失去顺序平衡，解读时须同时查看全量结果和 `receiveBufferOverflows`。

### 对照每条流同时只承载一次调用的效果

工作流 `quic-workers` 对应 `--scenario workers`，要求会话数等于并发数，范围 2 至 64。三个对照组都只建立一条物理连接，并准备相同数量的会话。`balanced` 让一个客户端动态选路。`cyclic` 和 `owned` 各为每条流建立一个单会话客户端，共用同一 QUIC 工厂。前者按调用编号轮转，后者让每个并发调用循环持续使用自己的会话，完成一次再发下一次。

比较两个固定映射组可以观察调度策略的影响。与动态选路比较时还要考虑客户端数量和预热分布的差别。按服务端会话和客户端调用编号核对每次分派及时间区间。`owned` 要求同一会话的在途区间没有交叠，复用已准备的流，不为每次 RPC 重新建流。
