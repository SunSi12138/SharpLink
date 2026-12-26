# PendingRequestTable 的 Unary 并发诊断

## 先看哪条路径

按提交记录表容量、寻址冲突、锁等待与数组切换。先在同一提交对照原版与插桩的运行代价，再决定能否用这批样本解释吞吐变化。

- 存储从内联槽一次切换到按容量分配的数组，原槽保持到旧调用退出。初次重叠产生的分配和初始化锁开销应看预热。长驻首个请求还可能延长过渡期，此处没有模拟。
- 稳态按请求 ID 低位直接寻址。容量预留与归还共享一个计数，发号共享另一个计数。插槽冲突少时仍可能存在跨核写入成本。分片若仍保留这些计数，无法消除这些写入。拆分容量还需保留全局上限、满表等待唤醒和归零通知。池已经按线程分片。
- 复用的 PendingCall 以完整 ID、槽引用和 CompletionGate 内重新检查来判断归属。无锁查询还需排除同一对象跨连接复用。保留在同一锁内判断期限和 CAS 摘槽的顺序，以及取消、发布和计量回调的现有次序。此探针不改 TryTakeMatchingCall、超时扫描或取消路径。

## 在 GitHub Linux 运行

从仓库根目录运行，需要 Python 3.10+、Git、本仓库的 `./.github/actions/setup-dotnet`，以及目标提交的本地对象。只构建可信提交。每次使用新输出目录。

```sh
python3 -B eng/perf/pending/test_probe.py
python3 -B eng/perf/pending/run.py --check
python3 -B eng/perf/pending/run.py "$RUNNER_TEMP/pending-smoke" --concurrency 1 64 --warmup 1024 --samples 4096
python3 -B eng/perf/pending/run.py "$RUNNER_TEMP/pending-full" --revision HEAD
```

前三条用于冒烟，前两条只校验合成数据与源码锚点。可把 `--revision <SHA>` 用于检查或运行其他提交。脚本从 Git 取出两个临时副本，两份均替换基准入口并开放夹具内的表，只有 trace 副本插桩。在两份快照中分别核对目标提交的 SDK 版本，一致后记录在 machine.json。构建 Release net10.0，关闭分层编译。每次构建限 600 秒，每个进程限 180 秒。用 upload-artifact 保留输出目录下的 machine.json、各日志、raw.jsonl 和成功后生成的 sites.csv。共享 runner 只验证可运行性。性能归因应在固定硬件和负载下重复，分别保留运行结果。

## 读数

默认 c1、8、16、32、64，每档 plain 和 trace 各一进程，逐档交换先后。c 为同一 TCP loopback 会话上的闭环 worker 数，实际可用核心还受亲和性和配额限制。生成的 Add 调用使用同步处理程序，无请求期限。每进程先预热 16,384 次，再测 65,536 次。每窗核对返回值、服务端调用数、同会话排空和空表。trace 额外核对预留、发号、跳槽、CAS、读取、锁、归还及数组切换的数量关系。

- 用 plain 和 trace 的 calls × tickHz / elapsedTicks 观察插桩扰动。端到端回归评估另用未插桩的 [高并发矩阵](../high-concurrency/README.md)做 A/A 和多轮配对 A/B。
- sites.csv 中 ClockPair 给出同进程连续读钟的量级。meanNs、maxNs 包含读钟和调度噪声，结合 zeroTicks、至少 1 和 10 微秒的次数判断精度。每个线程单独累计，threads 和 busiestThreadSamples 表示参与线程数和最忙线程的样本数。线程分布不能推断缓存一致性流量。
- Reserve、NextId 和 Release 测共享原子操作。InlineAttempt 包含初始化锁及可能执行的 InlineCas，PrepareFlat 包含可能的 AllocateArray。ProbeSlot 测检查空槽，lost 为占用或预留而跳过。InlineAttempt 的 lost 包含已开始切换而跳过内联的情况。各 Cas 的 lost 只计比较失败。FullRoundYield 计整轮找不到槽位后让出执行权。
- PublishRead 和 ResponseRead 包括寻址及首次读槽。两类 Gate 各计从尝试加锁到取得锁，沿用该提交的锁类型。锁内记录会延长持锁时间，计时项可嵌套，不能直接相加。此处只观察成功响应。任何表结构或代次原型都还需通过 [生命周期、饱和与恢复矩阵](../../../doc/pending-request-matrix.md)。
