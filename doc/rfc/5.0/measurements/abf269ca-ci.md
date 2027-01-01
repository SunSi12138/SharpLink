# PR #1503 的传输、观测、部署与压缩验证

[工作流 53112914162](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162) 检出 GitHub 为 PR 生成的临时合并提交 `3062677f2d2e33c76166327eb7b792e4373a2005`，来源为 `abf269ca` 和 `0957ec6e`。以下数字只用于描述这一次构建。相邻版本的原始数据仅适用于各自的提交。

Linux .NET 10 完整集成 1,835/1,835，零跳过。严格异常模式下 Node 272/272，Emit 4/4，网关 102/102。另行构建 Linux x64 NativeAOT 子进程，Emit、解释器与原生程序互读 1/1。Windows 与 Linux 各自的 .NET 10 和 .NET 11 QUIC 作业均成功。

## RFC-524 和 RFC-525 传输

Windows 上的 [工件 18390753442](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390753442) 与 [工件 18390587445](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390587445)、Linux 上的 [工件 18391201213](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391201213) 与 [工件 18390963768](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390963768) 分别报告 .NET 10.0.16 和 11.0.1 的 QUIC 成功记录。每组核对 TCP、TLS、QUIC、UDS、命名管道、匿名管道、共享内存各 2 种进程拓扑。56 条记录均包含分段头、131,075 字节正文、拒绝超限、前缀、写入压力取消及关闭结果。

Linux x64，单流会话。五轮中位数，吞吐单位为操作每秒，P99 单位为毫秒。每组 4 个会话和 8 个工作线程，每轮计时 512 次，弱网设为 10 ms 延迟及 0.5% 丢包。已从 60 组客户端、服务端及内核记录复算首调、握手、吞吐、排队、资源、业务错误率和延迟分布。丢包值是五轮的合计，分别列出全程和稳态。

| 运行时 | 网络 | 载体 | 吞吐 | 稳态 P99 | 服务端准入 P99 (μs) | 业务错误率 | 全程丢包 | 稳态丢包 |
|---|---|---|---:|---:|---:|---:|---:|---:|
| .NET 10 | loopback | TCP/TLS | 34,331.1 | 2.300 | 23.3 | 0.00% | 0 | 0 |
| .NET 10 | loopback | QUIC 共享父连接 | 26,978.6 | 2.196 | 36.8 | 0.00% | 0 | 0 |
| .NET 10 | loopback | QUIC 独立父连接 | 21,766.8 | 2.250 | 17.6 | 0.00% | 0 | 0 |
| .NET 10 | netem | TCP/TLS | 328.2 | 47.872 | 161.7 | 0.00% | 38 | 26 |
| .NET 10 | netem | QUIC 共享父连接 | 390.4 | 22.402 | 69.0 | 0.00% | 13 | 9 |
| .NET 10 | netem | QUIC 独立父连接 | 378.6 | 43.581 | 76.0 | 0.00% | 33 | 30 |
| .NET 11 | loopback | TCP/TLS | 10,638.0 | 2.562 | 124.8 | 0.00% | 0 | 0 |
| .NET 11 | loopback | QUIC 共享父连接 | 8,926.8 | 3.337 | 102.4 | 0.00% | 0 | 0 |
| .NET 11 | loopback | QUIC 独立父连接 | 9,156.2 | 3.098 | 67.6 | 0.00% | 0 | 0 |
| .NET 11 | netem | TCP/TLS | 332.2 | 23.317 | 151.3 | 0.00% | 15 | 9 |
| .NET 11 | netem | QUIC 共享父连接 | 375.6 | 23.340 | 122.6 | 0.00% | 17 | 11 |
| .NET 11 | netem | QUIC 独立父连接 | 368.3 | 43.690 | 79.4 | 0.00% | 30 | 23 |

[工件 18390383290](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390383290) 和 [工件 18391476426](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391476426) 保留队列、握手、首调和每轮原始数据。

## RFC-526 观测

TCP 回环，8 并发。每行 1,024 次预热、8,192 次计时，三种模式轮换五轮。吞吐和分配均含进程内两端。以下取中位数。

| 模式 | 吞吐 | B/调用 | 每组租约取得 | 每组租约归还 |
|---|---:|---:|---:|---:|
| disabled | 60,297.1 | 1,409.2 | 0 | 0 |
| meter | 53,214.3 | 2,044.3 | 9216 | 9216 |
| meter-and-all-activities | 39,517.8 | 3,913.2 | 9216 | 9216 |

[工件 18390814218](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390814218) 的计数包含预热。关闭监听器时无计数。短窗口受调度和预热波动影响。

## RFC-527 单包消费者

Linux x64 发布目录字节数，排除符号。以下消费者使用本次工作流生成的 [工件 18391355963](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391355963) 内的包，已逐包核对摘要。

| 运行时 | 发布方式 | 纯出站 | 纯入站 | 双向 |
|---|---|---:|---:|---:|
| .NET 10 | untrimmed | 86,372,965 | 86,373,989 | 86,378,085 |
| .NET 10 | aot | 7,992,344 | 7,983,368 | 8,304,536 |
| .NET 11 | untrimmed | 88,047,652 | 88,048,676 | 88,052,772 |
| .NET 11 | aot | 8,005,216 | 7,992,160 | 8,313,328 |

[工件 18391352588](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391352588) 和 [工件 18391695036](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391695036) 含裁剪、AOT 及实际调用结果。动态客户端消费见 [工件 18390224965](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390224965) 和 [工件 18391640709](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18391640709)。

## RFC-529 压缩

Zstd，正向和回调分别测量。每格 5 轮，每轮预热 16 次、验证 128 次，合计 15,360 次计时调用。各列取五轮中位数，CPU 和字节数为一轮总量。

| 载体 | 方向 | 模式 | 请求 B | 响应 B | CPU ms | P99 μs |
|---|---|---|---:|---:|---:|---:|
| named-pipe | 正向 | both | 8,832 | 7,040 | 55.87 | 162.9 |
| named-pipe | 正向 | random | 1,054,080 | 1,052,288 | 119.18 | 334.5 |
| named-pipe | 正向 | raw | 1,054,080 | 1,052,288 | 53.52 | 164.2 |
| named-pipe | 正向 | requests | 8,832 | 1,052,288 | 56.74 | 166.0 |
| named-pipe | 正向 | responses | 1,054,080 | 7,040 | 55.44 | 170.0 |
| named-pipe | 正向 | small | 71,040 | 69,248 | 32.10 | 88.6 |
| named-pipe | 回调 | both | 8,832 | 7,040 | 56.49 | 172.2 |
| named-pipe | 回调 | random | 1,054,080 | 1,052,288 | 87.99 | 275.8 |
| named-pipe | 回调 | raw | 1,054,080 | 1,052,288 | 49.66 | 141.8 |
| named-pipe | 回调 | requests | 8,832 | 1,052,288 | 53.88 | 154.2 |
| named-pipe | 回调 | responses | 1,054,080 | 7,040 | 57.26 | 157.9 |
| named-pipe | 回调 | small | 71,040 | 69,248 | 32.39 | 93.8 |
| tcp | 正向 | both | 8,832 | 7,040 | 87.95 | 421.5 |
| tcp | 正向 | random | 1,054,080 | 1,052,288 | 128.93 | 682.2 |
| tcp | 正向 | raw | 1,054,080 | 1,052,288 | 75.47 | 236.9 |
| tcp | 正向 | requests | 8,832 | 1,052,288 | 83.87 | 265.2 |
| tcp | 正向 | responses | 1,054,080 | 7,040 | 97.91 | 406.3 |
| tcp | 正向 | small | 71,040 | 69,248 | 39.92 | 135.2 |
| tcp | 回调 | both | 8,832 | 7,040 | 101.34 | 409.4 |
| tcp | 回调 | random | 1,054,080 | 1,052,288 | 136.11 | 569.3 |
| tcp | 回调 | raw | 1,054,080 | 1,052,288 | 78.80 | 303.6 |
| tcp | 回调 | requests | 8,832 | 1,052,288 | 98.49 | 253.5 |
| tcp | 回调 | responses | 1,054,080 | 7,040 | 104.00 | 461.7 |
| tcp | 回调 | small | 71,040 | 69,248 | 40.10 | 141.6 |

[工件 18390814218](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390814218) 的 `compression.json` 保留逐次耗时、压缩数和分配。该探针只覆盖 Unary，流内更新和失败回收另由集成测试验证。

## RFC-527 与 RFC-530 同批核验

[工件 18390773673](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390773673) 的 13 份公开 API 和 SDK 转发清单已分别与本次源码基线、双框架构建和解包记录逐字节核对，24 份库及符号包的摘要与清单一致。独立消费者使用的 12 个库也已按原包重算。

[工件 18390423142](https://github.com/SunSi12138/SharpLink/actions/runs/53112914162/artifacts/18390423142) 记录相同的提交、工作流、工具及库清单摘要。离线演练包含 25 次逐件移除、24 个连续中断点、三种文件冲突和完整批次的重复请求。逐项重算的重试列表与记录一致。该演练没有签名或发布副作用。

[PR Fast](https://github.com/SunSi12138/SharpLink/actions/runs/53112914122/job/164470628908) 的格式、单元 3,548/3,548、生成器 360/360、负载 77/77 和流式 23/23 均通过。[Intel iOS 模拟器](https://github.com/SunSi12138/SharpLink/actions/runs/53112914139/job/164470769964) 在先决条件处失败，镜像 Xcode 26.6 低于所需的 27.2，此平台未执行。Android 和 iOS ARM64 均通过。

## 三平台测试清单回放

[普通 Nightly](https://github.com/SunSi12138/SharpLink/actions/runs/53112945460) 的测试矩阵检出 `abf269ca9c65cac7411db4e8d336be244e558540`，尝试号为 1。核对上传包摘要后，用同提交的 `eng/release_tests.py` 在本地复算五个程序集的发现清单、用例标识与结果、作业时间范围和各自的 TUnit 报告标识。

| 平台 | 单元 | 生成器 | 负载 | 流式负载 | 集成 | 失败 | 跳过 |
|---|---:|---:|---:|---:|---:|---:|---:|
| [Linux](https://github.com/SunSi12138/SharpLink/actions/runs/53112945460/artifacts/18391223586) | 3,548 | 360 | 77 | 23 | 1,835 | 0 | 0 |
| [Windows](https://github.com/SunSi12138/SharpLink/actions/runs/53112945460/artifacts/18390824477) | 3,548 | 360 | 77 | 23 | 1,835 | 0 | 0 |
| [macOS](https://github.com/SunSi12138/SharpLink/actions/runs/53112945460/artifacts/18390274752) | 3,548 | 360 | 77 | 23 | 1,835 | 0 | 0 |

合计 17,529 次默认用例执行。5 个单元探针和 2 个集成探针在发现清单中按显式用例单列，由隔离驱动程序执行，不计入本表。本表不证明混沌长稳或受保护分支的发布门禁已经通过。
