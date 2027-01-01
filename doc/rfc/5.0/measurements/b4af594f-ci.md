# PR #1503 的传输、观测、部署与压缩验证

[工作流 53081029485](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485) 检出 GitHub 为 PR 生成的临时合并提交 `b45835b7b60b31d80d47210acdd7d4c446e70f31`，来源为 `b4af594f` 和 `0957ec6e`。以下数字只用于描述这一次构建。相邻版本的原始数据仅适用于各自的提交。

Linux .NET 10 完整集成 1,773/1,773，零跳过。严格异常模式下 Node 235/235，Emit 4/4，网关 92/92。另行构建 Linux x64 NativeAOT 子进程，Emit、解释器与原生程序互读 1/1。Windows 与 Linux 各自的 .NET 10 和 .NET 11 QUIC 作业均成功。

## RFC-525 传输

Linux x64，单流会话。五轮中位数，吞吐单位为操作每秒，P99 单位为毫秒。内核丢包取自队列统计。

| 运行时 | 网络 | 载体 | 吞吐 | 稳态 P99 | 业务错误率 | 内核丢包 |
|---|---|---|---:|---:|---:|---:|
| .NET 10 | loopback | TCP/TLS | 22,489.6 | 1.792 | 0.00% | 0 |
| .NET 10 | loopback | QUIC 共享父连接 | 18,986.9 | 1.982 | 0.00% | 0 |
| .NET 10 | loopback | QUIC 独立父连接 | 17,507.9 | 2.073 | 0.00% | 0 |
| .NET 10 | netem | TCP/TLS | 322.7 | 22.596 | 0.00% | 28 |
| .NET 10 | netem | QUIC 共享父连接 | 379.2 | 22.226 | 0.00% | 13 |
| .NET 10 | netem | QUIC 独立父连接 | 369.7 | 40.854 | 0.00% | 36 |
| .NET 11 | loopback | TCP/TLS | 14,107.1 | 1.802 | 0.00% | 0 |
| .NET 11 | loopback | QUIC 共享父连接 | 12,550.0 | 2.153 | 0.00% | 0 |
| .NET 11 | loopback | QUIC 独立父连接 | 12,190.6 | 2.301 | 0.00% | 0 |
| .NET 11 | netem | TCP/TLS | 319.9 | 48.320 | 0.00% | 36 |
| .NET 11 | netem | QUIC 共享父连接 | 371.8 | 22.595 | 0.00% | 17 |
| .NET 11 | netem | QUIC 独立父连接 | 365.6 | 43.720 | 0.00% | 38 |

[工件 18377928611](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18377928611) 和 [工件 18377732119](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18377732119) 保留队列、握手、首调和每轮原始数据。

## RFC-526 观测

TCP 回环，8 并发。每行 1,024 次预热、8,192 次计时，三种模式轮换五轮。吞吐和分配均含进程内两端。以下取中位数。

| 模式 | 吞吐 | B/调用 | 每组租约取得 | 每组租约归还 |
|---|---:|---:|---:|---:|
| disabled | 63,491.0 | 2,233.8 | 0 | 0 |
| meter | 59,698.7 | 2,593.6 | 9216 | 9216 |
| meter-and-all-activities | 38,851.8 | 4,465.7 | 9216 | 9216 |

[工件 18378451298](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378451298) 的计数包含预热。关闭监听器时无计数。短窗口受调度和预热波动影响。

## RFC-527 单包消费者

Linux x64 发布目录字节数，排除符号。以下消费者使用本次工作流生成的 [工件 18378291896](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378291896) 内的包，已逐包核对摘要。

| 运行时 | 发布方式 | 纯出站 | 纯入站 | 双向 |
|---|---|---:|---:|---:|
| .NET 10 | untrimmed | 86,363,749 | 86,364,773 | 86,368,869 |
| .NET 10 | aot | 7,975,864 | 7,975,000 | 8,300,376 |
| .NET 11 | untrimmed | 88,038,436 | 88,039,460 | 88,043,556 |
| .NET 11 | aot | 7,988,784 | 7,987,920 | 8,309,264 |

[工件 18378037252](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378037252) 和 [工件 18377288999](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18377288999) 含裁剪、AOT 及实际调用结果。动态客户端消费见 [工件 18378745580](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378745580) 和 [工件 18378810166](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378810166)。

## RFC-529 压缩

Zstd，正向和回调分别测量。每格 5 轮，每轮预热 16 次、验证 128 次，合计 15,360 次计时调用。各列取五轮中位数，CPU 和字节数为一轮总量。

| 载体 | 方向 | 模式 | 请求 B | 响应 B | CPU ms | P99 μs |
|---|---|---|---:|---:|---:|---:|
| named-pipe | 正向 | both | 8,832 | 7,040 | 65.88 | 160.9 |
| named-pipe | 正向 | random | 1,054,080 | 1,052,288 | 103.64 | 328.6 |
| named-pipe | 正向 | raw | 1,054,080 | 1,052,288 | 36.20 | 116.9 |
| named-pipe | 正向 | requests | 8,832 | 1,052,288 | 52.40 | 163.7 |
| named-pipe | 正向 | responses | 1,054,080 | 7,040 | 48.37 | 156.4 |
| named-pipe | 正向 | small | 71,040 | 69,248 | 21.95 | 56.6 |
| named-pipe | 回调 | both | 8,832 | 7,040 | 59.17 | 195.3 |
| named-pipe | 回调 | random | 1,054,080 | 1,052,288 | 86.85 | 303.1 |
| named-pipe | 回调 | raw | 1,054,080 | 1,052,288 | 39.15 | 127.2 |
| named-pipe | 回调 | requests | 8,832 | 1,052,288 | 49.48 | 133.1 |
| named-pipe | 回调 | responses | 1,054,080 | 7,040 | 59.47 | 163.2 |
| named-pipe | 回调 | small | 71,040 | 69,248 | 22.04 | 57.8 |
| tcp | 正向 | both | 8,832 | 7,040 | 90.17 | 410.6 |
| tcp | 正向 | random | 1,054,080 | 1,052,288 | 105.06 | 553.3 |
| tcp | 正向 | raw | 1,054,080 | 1,052,288 | 64.08 | 214.0 |
| tcp | 正向 | requests | 8,832 | 1,052,288 | 76.78 | 275.9 |
| tcp | 正向 | responses | 1,054,080 | 7,040 | 69.79 | 311.0 |
| tcp | 正向 | small | 71,040 | 69,248 | 28.53 | 120.1 |
| tcp | 回调 | both | 8,832 | 7,040 | 93.33 | 387.3 |
| tcp | 回调 | random | 1,054,080 | 1,052,288 | 132.11 | 638.8 |
| tcp | 回调 | raw | 1,054,080 | 1,052,288 | 58.78 | 221.8 |
| tcp | 回调 | requests | 8,832 | 1,052,288 | 77.50 | 282.3 |
| tcp | 回调 | responses | 1,054,080 | 7,040 | 76.32 | 338.4 |
| tcp | 回调 | small | 71,040 | 69,248 | 28.37 | 111.6 |

[工件 18378451298](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378451298) 的 `compression.json` 保留逐次耗时、压缩数和分配。该探针只覆盖 Unary，流内更新和失败回收另由集成测试验证。

## RFC-527 与 RFC-530 同批核验

[工件 18378601098](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378601098) 的 13 份公开 API 和 SDK 转发清单已分别与本次源码基线、双框架构建和解包记录逐字节核对，24 份库及符号包的摘要与清单一致。独立消费者使用的 12 个库也已按原包重算。

[工件 18378555819](https://github.com/SunSi12138/SharpLink/actions/runs/53081029485/artifacts/18378555819) 记录相同的提交、工作流、工具及库清单摘要。离线演练包含 25 次逐件移除、24 个连续中断点、三种文件冲突和完整批次的重复请求。逐项重算的重试列表与记录一致。该演练没有签名或发布副作用。

[PR Fast](https://github.com/SunSi12138/SharpLink/actions/runs/53081029478/job/164370550310) 的格式、单元 3,548/3,548、生成器 355/355、负载 77/77 和流式 23/23 均通过。[实验性 Intel 模拟器](https://github.com/SunSi12138/SharpLink/actions/runs/53081029513/job/164370736370) 的 Xcode 26.6 未达到 27.2，未执行该架构的模拟器测试。

## 运行时长和中断恢复

[夜间矩阵](https://github.com/SunSi12138/SharpLink/actions/runs/53081036367)使用分支实际提交 `b4af594f`。Windows、macOS 和 Linux 的构建与集成作业均成功。Windows 运行了 3,548 项单元、355 项生成器、77 项负载和 1,773 项集成测试，失败与跳过均为 0。上一轮 `1ea01919` 的四项 Windows 失败均已复验。

下表将上一轮的两项 60 分钟测试与本次三项混沌测试分开标注。每个工件均为 Release 的最终报告，32 并发，.NET 10.0.16。实际秒数取自 `ActualElapsedSeconds`，独立于计划时长。

| 提交 | 平台 | 传输 | 计划秒数 | 实际秒数 | 重启次数 | 成功次数 | 非预期失败 | 原始工件 |
|---|---|---|---:|---:|---:|---:|---:|---|
| `1ea01919` | Linux | Tcp | 3600 | 3,600.250 | 59 | 44,126,317 | 0 | [18379452509](https://github.com/SunSi12138/SharpLink/actions/runs/53078800377/artifacts/18379452509) |
| `1ea01919` | Linux | SharedMemory | 3600 | 3,600.250 | 59 | 44,962,237 | 0 | [18380415566](https://github.com/SunSi12138/SharpLink/actions/runs/53078800377/artifacts/18380415566) |
| `b4af594f` | Linux | SharedMemory | 7200 | 7,199.475 | 236 | 89,490,893 | 0 | [18383805377](https://github.com/SunSi12138/SharpLink/actions/runs/53081036367/artifacts/18383805377) |
| `b4af594f` | macOS | SharedMemory | 7200 | 7,199.008 | 234 | 23,670,681 | 0 | [18383700541](https://github.com/SunSi12138/SharpLink/actions/runs/53081036367/artifacts/18383700541) |
| `b4af594f` | Windows | SharedMemory | 7200 | 7,198.988 | 217 | 38,746,758 | 0 | [18382184745](https://github.com/SunSi12138/SharpLink/actions/runs/53081036367/artifacts/18382184745) |

三项混沌作业都返回成功。其实际计时分别比 7,200 秒短约 0.5 至 1.1 秒，不能当作完整的连续 7,200 秒样本。

- `1ea01919` 的[动态模块工件 18379636767](https://github.com/SunSi12138/SharpLink/actions/runs/53078800377/artifacts/18379636767)记录 3,601 秒、279 轮、2,790 个测试进程，客户端注册替换 27,900 次，框架引用卸载 558 次。
- `b4af594f` 的[动态模块工件 18383745453](https://github.com/SunSi12138/SharpLink/actions/runs/53081036367/artifacts/18383745453)记录 7,200 秒、356 轮、3,560 个测试进程，客户端注册替换 35,600 次，框架引用卸载 712 次。

这些作业使用各自的负载和提交，均不能替代单一候选、单一进程连续 86,400 秒的 Node 混合长稳。
