# 单会话高并发对照

在同一台空闲主机上顺序运行两个已提交的版本。默认矩阵含 Unary 和 SendPump，均测 c1、8、16、32、64。c 是共享一个会话的闭环 worker 数。每个 worker 等待一次操作完成才发下一次。并发数不能用来推断核心数、同时在途数或开放到达时的尾延迟。

## 运行

从仓库根目录执行。需要 Python 3.10+、Git、仓库固定的 SDK 和 .NET 10 运行时。GitHub Linux 可使用仓库的 `./.github/actions/setup-dotnet`，先确保本地有两个可信提交的完整对象。Windows 可用同样的命令，可把 `python3` 换成 `py -3`。首次构建需要可用的 NuGet 源或缓存。每次使用新的输出目录。

```sh
# 合成数据自测，无构建
python3 -B eng/perf/high-concurrency/test_probe.py

# 同版本 A/A 冒烟，检查两条路径和并发边界
python3 eng/perf/high-concurrency/run.py artifacts/perf/aa-smoke --baseline HEAD --candidate HEAD --concurrency 1 64 --warmup 1024 --samples 4096

# 完整对照，两个提交可替换为本地完整 SHA
python3 eng/perf/high-concurrency/run.py artifacts/perf/ab-01 --baseline HEAD~1 --candidate HEAD --rounds 1
```

- 运行器用 `git archive` 在临时目录各建一份快照，只替换各自的基准入口。未提交的产品改动不会进入快照。两端分别构建 Release net10.0，并固定 `DOTNET_TieredCompilation=0`。SDK、关键夹具源码、运行时、GC 模式、可见处理器数或时钟频率不一致会停止。进程超时 180 秒，构建各限 600 秒。失败时检查已留存的日志，完整结果应含 `summary.csv`。
- 每格每轮启动四个独立进程，奇数轮 AB、BA，偶数轮 BA、AB。每进程预热 16,384 次，随后量测 65,536 次，均分给各 worker。一次完整默认运行包括两次构建、40 个进程、3,276,800 次操作和 25 MiB 原始 tick。按每进程 2–10 秒、构建共 1–4 分钟估算约 3–11 分钟，实际取决于机器和还原缓存。
- 可用 `--cases unary` 或 `--cases pump`、`--concurrency 1 32` 缩小范围。两个次数必须能被所有选中并发度整除。短跑用于检查功能。评估变化时用相同完整参数先跑 A/A，再跑多轮对照，例如 `--rounds 3`。保留整份目录并注明机器负载。共享 CI 仅用于结构验证。

## 读数边界

- Unary 复用 `RpcAllocationBaselineFixture` 的生成 Add、同步处理程序、单条已准备的 TCP loopback 连接，双端同进程，禁用请求期限。逐次核返回值，每窗核服务端调用数和原会话排空。
- Pump 使用与 `SendPumpFlushBenchmarks` 一致的 Balanced 客户端 RpcSession、空负载 Response 帧和逐次强制刷新。复用隔离基准的 `ProbeTransportConnection`。内存 Pipe 的暂停和恢复阈值均为 1 字节，使每批非空刷新等待异步读端消费。每窗核读端总字节和原会话空闲。读端不解析帧。结果包括租借、写头、排队、刷新、读端及调度开销，不代表网络吞吐、带宽受限传输或大包饱和。
- 进程内先分配每窗 worker 任务和整批时间数组，循环直接等待 ValueTask，每次写一个 tick 差值。墙钟从释放起跑信号到全部 worker 完成，包括任务调度和结果校验。延迟从调用前（Pump 从租借前）到等待返回，含续体调度。排空检查、排序和写报告在窗外。
- `machine.json` 保存提交、工具与二进制摘要、SDK、CPU 和系统环境。Linux 另列可见亲和性、来宾拓扑和根 cgroup v2 配额（可读时），不能排除嵌套限额、虚拟化和邻机干扰。Windows 记录 CPU 型号和逻辑处理器数。
- `raw.jsonl` 每个进程一行，分 warmup 和 steady。每个同名 `.bin` 按预热、正式顺序保存小端有符号 64 位 Stopwatch tick 差值，每窗按 worker 连续排列，非全局时间序。用 `tickHz` 换算墙钟和延迟。P50、P99、P99.9（`p999Us`）采用最近秩，默认每窗最慢 0.1% 仅约 66 个样本。
- `cpuTicks` 为进程 CPU 时间（100 ns 单位），`avgCores` 为 CPU 秒除以墙钟秒。CPU 快照包围分配快照，短窗可能受系统计时粒度影响。B/op 用 `GC.GetTotalAllocatedBytes(precise: true)` 的进程增量除以完成数，包含夹具、任务续体和后台工作。此窗口止于逻辑完成，分配门和物理排空分配证据仍需独立运行。
- `pairs.csv` 逐轮按执行顺序列出 steady 窗的 A、B、B−A 和 (B/A−1)×100。A 为零时百分比留空。`summary.csv` 按 AB、BA 和合并三组分别取每列中位数，百分比列为配对变化的中位数。若顺序效应明显或差异落在 A/A 波动内，保留不确定结论。工具不设自动性能判定。

## Linux x64 调度观测

在 GitHub Actions 的 Linux x64 运行器上可用普通账号另跑一组。先在新的目录做同版冒烟，再用与默认对照相同的提交和样本参数另跑。其他平台仍可运行默认探针。

```sh
python3 eng/perf/high-concurrency/run.py artifacts/perf/scheduling-aa --scheduling --baseline HEAD --candidate HEAD --concurrency 1 64 --warmup 1024 --samples 4096
python3 eng/perf/high-concurrency/run.py artifacts/perf/scheduling-ab --scheduling --baseline HEAD~1 --candidate HEAD --rounds 1
```

- 仅 `--scheduling` 在两份快照内编译 `SchedulingSnapshot.cs`，`machine.json` 标记 `mode=scheduling`。保留预热、AB/BA、调用与排空检查、逐次 tick 和样本校验。跳过分配、GC 和锁计数，CSV 只汇总调度与 CPU 指标。吞吐、延迟和分配比较使用默认运行的结果。
- 每窗在放行前和全部 worker 完成后分别读一次进程快照。`raw.jsonl` 中的 `scheduling` 保存 Linux `getrusage(RUSAGE_SELF)` 的主动切换增量 `voluntarySwitches`、非主动切换增量 `involuntarySwitches`、用户态和内核态 CPU 微秒增量 `userUs`、`systemUs`，以及 .NET `ThreadPool.CompletedWorkItemCount` 增量 `completedWorkItems` 和 `ThreadPool.ThreadCount` 起止值。调用失败则停止。
- `PerKOp` 表示每千次完成操作的次数。`cpuUsPerOp` 和 `avgCores` 使用用户态与内核态 CPU 时间之和。`poolThreadsDelta` 为窗口结束减开始，可为负，百分比留空。线程数仅覆盖线程池，起止差无法反映窗口中的峰值。
- 两类快照非原子，包含同进程的双端、夹具、运行时及边界开销。线程池工作项、上下文切换与唤醒没有一一对应关系。该模式无法统计精确唤醒次数或线程跨核迁移次数，也无法据此推断硬件性能。
