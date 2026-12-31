# SharpLink 5.0 同机性能复核

唯一对照是 3.x 最后一个正式版 [v3.3.0](https://github.com/SunSi12138/SharpLink/commit/a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867)，提交 `a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`。工具核对标签解引用、提交和源码版本号。缺少对照对象或两端探针不一致时停止比较，4.x 不纳入任何统计。历史分配预算和单版结构验证分别保存。

## 操作

在空闲的 Linux 机器上准备完整 Git 历史和标签、仓库指定的 SDK、.NET 10 运行时、tar、Python 3.10+。候选为干净的 5.0 检出。先查看计划，再选择实际可用的核心。每次运行使用新目录。

```sh
python3 -B eng/perf/v5/compare.py plan --profile full
taskset -c 0-3 python3 -B eng/perf/v5/compare.py run --profile standard --rounds 6 --output artifacts/performance/attempt-1
python3 -B eng/perf/v5/compare.py check --output artifacts/performance/attempt-1
python3 -B -m unittest discover -s eng/tests -p test_v5_performance.py
```

PR 进入待评审状态时自动执行 5 轮 smoke，保留原始样本。普通推送不触发压测。工作流 `performance-evidence.yml` 的 `v5-paired` 模式需设置 5 至 30 轮，建议偶数轮抵消先后顺序影响。保持 `source_sha` 为空。每一轮轮换先后顺序，每个版本独立启动新进程，在进程内启动该版两端并通过 TCP 回环通信。每次先显式完成绑定，服务端检查每个操作的唯一序号，接收方校验字节或流项次序。任意异常、超时或重复调用都会阻断本次证据采集。原始样本保存在 `raw/`，编译命令、DLL 摘要、SDK、CPU、核心集合和运行参数保存在 `manifest.json`。禁止把合成单元测试输入当成实测。

| 档位 | 工作量 |
|---|---|
| smoke | 256 B Echo，并发 8，各 128 次，仅用于检查工具 |
| standard | 并发 1/8/128 的 256 B Echo，16 项输出，128 项双工，1 MiB Echo，慢读者，双向服务、双端同时回调、小发送队列 |
| full | 在 standard 基础上另加 1/1000/10000 条已绑定的空闲连接。先确认文件描述符、端口、内存与时限 |

每个非空闲档位各跑固定并发与固定到达率。后者以计划发送时刻计时，饱和后等待时间计入延迟。两端共用同一份 `Workload.cs`，每个版本使用各自发布的构建图。版本差异集中在连接、服务发布与绑定。双向服务、回调和小队列在 3.3.0 没有同等配置，只执行候选，标记 `Unsupported`。双端回调的一个样本包括两个方向各一次外呼及回调。每条空闲连接各用独立客户端和同一监听端，按引用累计真实 Context 个数。工作集增量含两端和客户端运行时成本。机器不能承受的档位必须保留失败或跳过原因。

## 读报告

`summary.json` 保存每轮吞吐、P50/P99/P99.9、CPU 毫秒、进程分配字节、工作集、上下文个数和校验失败数的中位数及范围。连接准备和预热单独记录。原始延迟单位为 Stopwatch tick，频率见各自收据。配对变化为每轮候选除以对照减一的百分数，再取中位数。吞吐下降超过 5% 或 P99 增长超过 10% 标记 `Review` 并返回 2，须在新目录复跑并调查差异。不能用单次噪声认定回归。缺项、错序、环境不一致、身份错误或失败调用返回错误。检查命令重新从原始文件计算，拒绝篡改后的汇总值。

长稳和正确性验收另行执行，不能用短测替代。RC 至少执行以下混合负载和独立模块轮换验证，保留检查点、停止后的资源计数和最后一个未释放对象。标记仍需独立举证的取消订阅、回调排空、跨租户隔离与部署切换项。未通过的矩阵格不授予发布资格。

```sh
SHARPLINK_SOAK_DURATION=24h SHARPLINK_SOAK_REQUIRE_FULL_WORKLOAD=true bash eng/run-release-soak.sh
bash eng/run-generated-abi-dynamic-module-soak.sh
```
