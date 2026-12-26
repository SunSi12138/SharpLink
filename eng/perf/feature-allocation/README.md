# Feature allocation 双工作树对照

在同一台机器上依次运行 A（基线）和 B（候选），每个 profile 每轮启动两个独立的
[feature-matrix.py](../../feature-matrix.py) 进程。只采集 allocation smoke，不判定发布资格或性能达标。

## 准备

使用 Python 3.10+、Git、仓库 SDK 和 .NET 10 JIT。控制脚本从本仓库加载
[verify-feature-batches.py](../../verify-feature-batches.py)。准备两个独立、干净且固定到完整 SHA 的
Git 工作树。两个工作树须含现有矩阵脚本、相同的 feature 清单和 build_layout.py。
输出使用工作树外的新目录。Windows 建议短路径。单个输出目录同时只运行一个控制器。

先在目标平台预览。该命令只检查平台和本地清单，不访问工作树参数、构建或写报告。

~~~sh
python eng/perf/feature-allocation/run.py --plan-only
~~~

50 项清单排除两个只计时的 unary-split，Linux 默认 48 项。Windows 按原矩阵规则再排除两个 UDS，
默认 46 项。显式请求不支持的项会报错。脚本读取实际平台，不接受平台覆盖。

## 采集

下面的命令在控制仓库根目录执行。将变量替换为事先核对的完整小写 Git SHA。Windows PowerShell 示例
假设外层已将当前进程及其子进程的亲和性设为 0x55555555。

~~~powershell
python eng/perf/feature-allocation/run.py --baseline D:\a $BaseSha --candidate D:\b $NewSha --output D:\f1 --physical16 --orders AB BA
~~~

可选的 `--physical16` 在 64 位 Windows 上核对 Python 启动器的继承掩码和系统拓扑，
要求第 0 组 16 个双线程物理核各选一个线程。构建前和每次启动矩阵前检查，记录核掩码。
脚本不修改亲和性，未直接观测 .NET 子进程的调度或处理器数。也可结合 `--plan-only` 预检。

Linux 单独补 UDS 如下。移除 `--features` 和其后的两个值即可独立采集 Linux 全部 48 项。

~~~sh
python3 eng/perf/feature-allocation/run.py --baseline /work/a "$BASE_SHA" \
  --candidate /work/b "$NEW_SHA" --output /reports/uds \
  --features uds-unary-plain uds-unary-meter
~~~

- 默认每项按 AB 再 BA 运行。可用 `--orders BA AB BA AB` 等指定顺序和重复数。
  `--features` 接受空格分隔、互不重复的 ID。
- 首次运行按工作树分别执行 Release net10.0 非增量构建。已还原依赖时可用 `--no-restore`。
  `--dotnet` 可指定宿主。每次 Rebuild 将 MSBuild 的 TargetPath 和 NETCoreSdkVersion 写入
  `A-build.json` 或 `B-build.json`。构建产物路径必须与矩阵的 DLL 路径一致，且两树不能共用输出文件。
  支持 [SharpLinkBuildRoot](../../build-layout.md)。
- `campaign.json` 记录平台、主机、SDK、提交、清单、构建日志和 DLL 散列。
  bundle 摘要仅覆盖基准输出顶层 DLL、JSON、SO。保留原始目录和可信提交号，散列本身不能证明构建来源。
- `01-02/0001` 表示第一项第二轮首次尝试。每轮保留 A/B 的计划、日志、summary、raw、receipt。
  `pair.json` 按执行顺序记录命令、时间、错误和已有 raw/receipt 的 SHA-256。
- 单项失败后继续后续项。原命令附加 `--resume` 会复核工作树、构建产物和配置，不重新构建。
  已通过的整对重放验证后跳过，失败或中断的整对按原顺序在新编号目录重跑。
  构建失败、配置改变或已记录的证据损坏时应保留旧目录，修正原因后使用新的输出目录。

## 汇总

~~~sh
python3 eng/perf/feature-allocation/summarize.py /reports/linux48 --output /reports/table
python3 eng/perf/feature-allocation/summarize.py /reports/windows46 /reports/uds --output /reports/joint
~~~

单个平台直接传对应采集目录。第二条在 Linux 上重放复制来的 Windows 目录及 Linux UDS 目录，
要求 A/B 提交一致、所选项无重叠。复制时保留所有原始字节。每行标明主机与平台，不跨平台求平均。

- `summary.json` 包含实际完成数、未选项、缺失轮次、失败和中断历史，以及成功的每对数值及散列。
  成功项复核单项计划、工作树状态、DLL、原始内容、收据和实际运行时版本。重复 raw 会拒绝。
- `comparison.csv` 仅列齐备的 profile。保留每种计量单位和分侧数据。
  `@N` 区分原窗口的请求规模，排队格 N 表示迭代数。相同规模重复窗口取中位数。
  Typed 和具名流终态沿用收据的合计字节除以操作数。流的固定开销和稳态斜率分别按原收据两轮取中位数。
  不减空对照，不将终态、尝试、拒绝、主机调用、队列对或流项混为同一种 RPC。
- baseline / candidate 是轮次中位数，delta 是候选减基线，percent 以正基线为分母，其他情况留空。
  pairedDelta 是各对差值的中位数。没有阈值或显著性判断。
- 采集或汇总退出码 0 表示所选项齐备，1 表示有缺失轮次，2 表示配置、构建或证据校验错误。
  一个子集完成不代表已覆盖 48 项。

合成测试使用 `python3 -B eng/perf/feature-allocation/test_allocation.py`，不启动 dotnet。
