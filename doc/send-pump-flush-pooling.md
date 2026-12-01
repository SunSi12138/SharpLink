# T03：发送泵 flush helper 的池化与本地证据

这是 [#1001 T03](https://github.com/SunSi12138/SharpLink/issues/1001) 的两个内部 helper 子项。真实挂起的配对样本显示显著分配下降；**本次不能声明完整发送链严格 0GC，也不能声明生产吞吐或尾延迟验收通过**。

## 改动与生命周期

[`RpcSession.SendPump.cs`](../src/SharpLink.Runtime/RpcSession.SendPump.cs) 仅为 `FlushAndReleaseAsync` 和 `DrainProgressQueueAsync` 分别选择非泛型、泛型 `PoolingAsyncValueTaskMethodBuilder`。所有调用点仍直接、单次 await 返回值；没有把它们暴露给用户或转换成可重复消费的 Task。

`pending` 继续持有 batch：成功 flush 后通过原 `ReleaseFlushedBatch` 释放；错误、取消或结束结果仍走原终态 drain。公开 API、wire、frame 顺序、progress 公平性、queue credit、取消与 owner 释放逻辑均未改动。这里没有改 timed-batching helper 或 force-flush waiter。

[`SendPumpPooledFlushTests`](../test/SharpLink.UnitTests/Runtime/SendPumpPooledFlushTests.cs) 覆盖 normal/progress、inline/异步 continuation、连续成功复用，以及 fault、canceled/completed `FlushResult` 和 session cancellation。底层 source 注册后才允许完成，验证单次 `GetResult`、挂起时 owner/credit 保留，以及在途和排队 owner 各归还一次。该测试屏障证明内层 flush 挂起；外层 drain 的确定挂起由下述单 worker probe 建立。

## 取证身份与范围

2026-12-01 本地测量使用 SDK **11.0.100**、目标 **net10.0**、runtime **10.0.15**、Debian 13 x64、AMD EPYC 9V45、.NET 可见处理器数 4、workstation GC。人工传输 profile 为单 session、LowLatency、一个可复用的 23-byte frame，线程池固定为一个 worker。

| 对象 | 取证身份 |
| --- | --- |
| Base 源码 | `9a3b7bc13661857e093b9f523ee5548eaf11c100` |
| Candidate 标签 | `9a3b7bc1-plus-local-changes`，当时尚未提交的工作区构建；不是 Git SHA |
| Base Runtime DLL SHA256 | `7F742CEBB21B58FDF92164B160F57D02927C7E23F6E25AADDC1A555A9CC0B22E` |
| Candidate Runtime DLL SHA256 | `251666759AD764AA3D26330BAC751C54EE0803223DDD5BA7BEBCCA5F9F70DC9D` |

这些数据绑定上述 DLL。取证后 dev 前进到 `4efcf175c0f19bf8b8c05316c1b5bee28a30d462`（#1007）；该提交只改生成器及其测试，没有改 Runtime，但不能据此把历史样本称为新提交或最终 PR head 的发布验收。候选工作区同时包含其他优化；本 probe 的人工 writer 不经过 SharedMemory segment 路径。

[`send-pump` probe 与说明](../eng/perf/1001-low-risk-followups/send-pump/README.md) 在 source `OnCompleted` 后才排队完成。唯一 worker 必须先退出当前泵调用栈，因而 pending 模式中的 flush 和 progress drain 都真实挂起。每次操作等待 owner 返回、queued bytes 归零、source 消费、完成发布者退出及再次 idle。计量包含这些物理收尾与 harness 开销，不作扣除。

四个 case 各执行三个 base A/A，再执行 ABBA、BAAB；共 **44 个进程**，每进程预热 4,096 次、测量 20,000 次、保留一个样本。以下 paired median 各来自四个 base、四个 candidate 样本，A/A 独立保留。

## 原始分配结果

| Case | Base median total bytes | Candidate median total bytes | Base → candidate B/op | Candidate 四个原始 total bytes |
| --- | ---: | ---: | ---: | --- |
| normal / sync | 40 | 20 | 0.002 → 0.001 | 0、40、40、0 |
| normal / pending | 2,400,000 | 3,116 | **120 → 0.1558** | 0、6,192、6,192、40 |
| progress / sync | 40 | 20 | 0.002 → 0.001 | 0、40、0、40 |
| progress / pending | 5,121,008 | 0 | **256.0504 → 0** | 0、6,232、0、0 |

Candidate 的实际样本仍有 **0–6,232 bytes** 的进程分配。40、6,192、6,232 bytes 的来源没有通过独立 allocation trace 完整归因，不能直接称为噪声，也不能从原始总量中减去。`progress/pending` 的中位数为零不等于全部样本为零；本轮完整进程严格零分配资格没有通过。

分配正对照在 `progress/pending` 每操作注入 512-byte array：20,000 次测得 **10,720,672 bytes / 536.0336 B/op**，完整记录了注入成本及其他实际分配，证明计数器能观察该注入。

## 时序：保留噪声与未决项

冻结策略为：median elapsed/CPU 增长超过 10%，且超过相应 A/A relative range，才构成需调查或拒绝的明确回归信号；A/A range 超过 20% 时，相应 timing 为 INCONCLUSIVE。A/A relative range 为 `(max - min) / median`，不是置信区间。

| Case | Elapsed 变化 / A/A range | CPU 变化 / A/A range | P99 变化 / A/A range |
| --- | ---: | ---: | ---: |
| normal / sync | +4.61% / 15.23% | −1.38% / 11.67% | +34.85% / 58.65% |
| normal / pending | +12.84% / 13.62% | +4.61% / 27.87% | −16.89% / 44.53% |
| progress / sync | −5.01% / 17.95% | −16.37% / 15.97% | −13.76% / 31.41% |
| progress / pending | −4.08% / 28.90% | +6.54% / 34.71% | +9.89% / 52.83% |

`normal/pending` elapsed 的 +12.84% 未超过 13.62% 的 A/A range，因此没有满足冻结策略中的明确回归条件；这也不能排除真实退化。其 CPU、`progress/pending` 的 elapsed/CPU，以及全部 P99 都受到超过 20% 的 A/A 波动限制，相关结论为 **INCONCLUSIVE**。这些是人工 transport 加排空 barrier 的本地时序，不换算为生产 RPC QPS，也不作为完整性能非退化证明。

## 回归与门禁状态

- SendPump 定向集合：**52/52 passed，0 skipped**；新增测试单独运行：**12/12 passed，0 skipped**。
- 原 `send-pump-idle-wake-balanced` allocation gate：median **616.232 B/op**，范围 **615.552–617.152**，spread **1.600 B/op**；原 700 B/op、spread 5 B/op 门槛下 **PASS**。这仍是有其他开销的既有完整场景，不等于本 probe。
- 同一原 gate 注入 2,048 bytes/op：median **2,687.916 B/op**，按原门槛 **FAIL（预期正对照）**。
- 最终工作区全量 unit：base **2,271/2,299 passed、28 failed**；final candidate **2,292/2,320 passed、28 failed，0 skipped**。2,299 个共有测试状态全同，本轮工作区新增 21 例全部通过。失败主要涉及当前环境的 socket/管道限制及一个 `/tmp` fixture 路径。全量状态仍为 **FAIL**；最终完整日志与对照单独保留，不能用定向测试替代发布验收。
- 额外 net11 生命周期 smoke：使用实际 **net11.0 Runtime/Abstractions**，运行于 **.NET 11.0.0**；normal/progress × sync/pending 四组合各预热 256、执行 256 次，全部 lifecycle **PASS**、退出码 0。这是功能 smoke，没有执行 net11 A/A 和配对性能验收，不提供 net11 性能资格。该 smoke 使用 `4efcf175-plus-final-working-tree` 标签，Runtime DLL SHA256 为 `E63782D40702018D6B2E6E65855FCDB8CB32C6ABB9080ABF5874FF259B96BC8C`；它不替换上文 net10 配对测量的身份。

## 命令与证据位置

实现、测试与工具源码分别是：

- `src/SharpLink.Runtime/RpcSession.SendPump.cs`
- `test/SharpLink.UnitTests/Runtime/SendPumpPooledFlushTests.cs`
- `eng/perf/1001-low-risk-followups/send-pump/Program.cs`
- `eng/perf/1001-low-risk-followups/send-pump/run_paired.py`

以下以 `/absolute/evidence` 表示证据包根目录。`sendpump-paired-01/plan.json` 和每个 run 的 `command.json` 保存实际逐进程 argv 及本次运行使用的原始绝对路径；每个 run 同时保留 stdout、stderr、exit code 和 `measurement.json`。汇总为 `sendpump-paired-01/summary.json`，冻结策略副本为同目录 `premeasurement-policy.json`。这些是本次执行产物，复核时需同时提供原始证据目录。

本轮参数的等价复现入口如下；重复测量应使用新输出目录并保留首次失败：

```bash
sharplink_evidence=/absolute/evidence
sharplink_dotnet=/absolute/dotnet/dotnet
DOTNET_PROCESSOR_COUNT=4 python3 eng/perf/1001-low-risk-followups/send-pump/run_paired.py \
  --dotnet "$sharplink_dotnet" \
  --base "$sharplink_evidence/probe-base/SharpLink.Benchmarks.dll" \
  --head "$sharplink_evidence/probe-head/SharpLink.Benchmarks.dll" \
  --base-revision 9a3b7bc13661857e093b9f523ee5548eaf11c100 \
  --head-revision 9a3b7bc1-plus-local-changes \
  --warmup 4096 --operations 20000 --samples 1 \
  --policy "$sharplink_evidence/premeasurement-policy.json" \
  --output "$sharplink_evidence/sendpump-paired-new"

"$sharplink_dotnet" "$sharplink_evidence/probe-head/SharpLink.Benchmarks.dll" \
  --kind progress --mode pending --warmup 4096 --operations 20000 --samples 1 \
  --inject-bytes 512 --label head-positive-control \
  --revision 9a3b7bc1-plus-local-changes \
  --output "$sharplink_evidence/sendpump-positive-control-new.json"

"$sharplink_dotnet" test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll \
  --allocation-gate --budgets eng/perf/allocation-budgets.json \
  --filter send-pump-idle-wake-balanced \
  --output "$sharplink_evidence/allocation-sendpump-gate-new.json"
```

原 gate 的正对照在最后一个命令添加 `--inject-bytes-per-operation 2048` 并更换输出文件。对应已保存报告为 `sendpump-positive-control.json`、`allocation-sendpump-gate-correct.json` 和 `allocation-sendpump-positive-control.json`。定向测试日志为 `tests-head-sendpump-all.log`、`tests-head-sendpump-console.log`；最终全量日志为 `tests-final-unit-full.log`，最终对照与归因见 `unit-failure-comparison-final.md` / `.json`，结构化报告为 `tests/final-unit-full/SharpLink.UnitTests-linux-net10.0.tunit-report.json`。首轮全量对照仍保留在 `unit-failure-comparison.md` / `.json`，没有覆盖历史结果。

net11 smoke 的逐项命令、退出码和 binary hash 见 `net11-smoke/summary.json` 及同目录四份原始 JSON；成功构建记录为 `build-probe-net11-verified.log`。构建需要同时传入 `-p:TargetFrameworks=net11.0 -p:TargetFramework=net11.0`，并让 `SharpLinkBin` 指向实际 net11.0 Runtime/Abstractions 与匹配依赖的目录，详见 probe README。首次 MTP IPC 权限失败、误用 `--case` 的 gate 启动失败也分别保留在 `tests-head-sendpump.log`、`allocation-sendpump-gate.log`，不计作测试通过或有效分配样本。
