# PR #1503 的桌面回归、传输与实包复核

三个桌面系统各通过 5,994 个默认用例。**本次 PR 传输矩阵有两项失败**，均发生在 Windows 跨进程 TCP 写入取消探针。下表区分两次运行的实际检出提交，均为第 1 次尝试。

| 运行 | 检出提交 | 本文复核范围 |
|---|---|---|
| [Nightly 53142818315](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315) | 分支 `69b8d2bd5ce2f737e2a80eaa2d7e71a63706eb3c` | 三平台 TUnit、Linux 隔离探针 |
| [PR 53142805571](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571) | 临时合并 `7cbfab75361f8bbe9691604ea0bc74e2849d319b` | 传输、5.0.0 包、互操作、部署与压缩 |

两次运行的工件元数据均指向分支头 `69b8d2bd`。PR 的包身份、审计表和测量报告均按临时合并提交核对。下文的离线复核使用已保存的工件与作业记录，没有重新构建或运行消费者。

## 桌面与隔离回归

[Linux](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221411)、[Windows](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221478) 和 [macOS](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221353) 作业均成功。`eng/release_tests.py` 按发现清单、原生报告和步骤时间重放共 17,982 次执行。每个平台均为单元 3,552、生成器 362、负载 77、流式负载 23、集成 1,980。失败、跳过、取消、超时和 flaky 计数均为零。

Linux 另有 7 个显式用例，共 33 个隔离进程。`eng/release_isolated.py` 核对了执行标识、顺序和收据中的 67 份文件摘要。隔离进程单独计数。

## Windows 失败与 Linux 传输结果

[Windows .NET 10](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173726) 和 [Windows .NET 11](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173827) 的 `quic` 作业在 `Require a live QUIC connection` 步骤失败。两份 `quic.log` 的最后一个测试标记均为 `tcp separate-process CancelBatch`。`TransportCases.PartialBatch.cs:83` 抛出 `InvalidDataException`，消息为 `The batch finished before the reader stalled.` 批次在读端阻塞前已完成，缺少预期的中途取消证据。两份日志均未到达 `QUIC_PASS`。独立的 [Windows 实包 QUIC](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164565904705) 在两框架均通过，项目构建的两项失败仍须单独复验。

[Linux .NET 10.0.16](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173957) 与 [Linux .NET 11.0.1](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173710) 均有 `QUIC_PASS`。TCP、TLS、QUIC、UDS、命名管道、匿名管道、共享内存各覆盖进程内和跨进程，共 28 条 `TRANSPORT_PASS`。逐条核对 16 字节头、131,075 字节正文、超限拒绝、前缀、压力取消和关闭。

Linux 另有 60 组客户端、服务端和内核记录。每组 4 个会话、8 个工作线程、512 次计时调用。`eng/perf/v5/transports.py` 复算的业务错误率均为零。下表给出五轮中位数，netem 延迟 10 ms、丢包率设为 0.5%。最后一列为五轮内核丢包数之和，回环均为零。

| .NET | 载体 | 回环操作/秒 | 回环 P99 ms | netem 操作/秒 | netem P99 ms | netem 全程 / 稳态丢包 |
|---|---|---:|---:|---:|---:|---:|
| 10 | TCP/TLS | 21,328.9 | 2.434 | 325.7 | 47.779 | 25 / 17 |
| 10 | QUIC 共享父连接 | 17,164.2 | 2.443 | 385.0 | 24.927 | 14 / 10 |
| 10 | QUIC 独立父连接 | 15,556.0 | 2.404 | 361.9 | 43.517 | 37 / 31 |
| 11 | TCP/TLS | 26,439.7 | 1.857 | 326.9 | 22.431 | 16 / 12 |
| 11 | QUIC 共享父连接 | 21,126.5 | 2.119 | 379.3 | 23.183 | 14 / 11 |
| 11 | QUIC 独立父连接 | 18,754.4 | 2.005 | 374.1 | 23.120 | 39 / 28 |

## 实包与互操作

[打包作业](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173467)通过。12 个库包及 12 个符号包的 SHA-256、SHA-512 与 API 审计表一致。逐包核对依赖、资产和身份，另核对 27 个程序集的 DLL 摘要及审计记录，含两个框架各 13 个运行时程序集和 1 个生成器。两框架 API 与分支的 5.0.0 基线一致，友元和类型转发检查通过。`packages.sha256` 文件的 SHA-256 为 `e908f7b4642289a35dab36ea2fc5154a7ea3606b0f67e19804377eb7056f7f35`。

- [Linux x64](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164565904739) 与 [macOS Arm64](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164565904774) 各完成 8 次 .NET 10/11 对端与 JIT、NativeAOT 子进程的组合交换，每次 23 个向量。用 `eng/release_interop.py` 核对布局、固定字节、方法投影和每平台 4 个单服务对照。跨架构结果一致。
- [.NET 10](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164565904749) 与 [.NET 11](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164565904839) 的动态客户端中，Emit、NativeAOT 解释器均与静态结果和 Merge 投影一致。每端各预热和计时 100 次，复算原始时钟及均值。每个框架 ProductAsync、SumAsync、JoinAsync、Merge 分别派发 403、3、3、6 次。`dynamic.json` 未写入运行号和尝试号，仅能通过 ZIP 元数据关联运行。
- 同两作业的命名管道 JIT 矩阵各覆盖静态、解释器和 Emit，逐后端复核 13 条轨迹，另核对 12 组类型样本。各框架轮换 5 轮，共 15 组，每组每方法预热 100 次、计时 1,000 次。由原始样本重算的摘要一致。8 代卸载后类型、程序集和上下文残留均为零。编解码、动态和流矩阵分别核对 8、7、7 个依赖包的 SHA-256。

## Linux x64 部署与压缩

`eng/release_measurements.py` 按原包、实际作业步骤时间和运行身份重放，结果与两份 `replay.json` 一致。下表为不含符号的部署字节数。

| .NET | 部署方式 | 纯出站 | 纯入站 | 双向 |
|---|---|---:|---:|---:|
| 10 | 未裁剪 | 86,394,469 | 86,395,493 | 86,399,589 |
| 10 | NativeAOT | 8,009,048 | 8,012,760 | 8,346,248 |
| 11 | 未裁剪 | 88,068,644 | 88,069,668 | 88,073,764 |
| 11 | NativeAOT | 8,021,920 | 8,029,728 | 8,350,976 |

每框架的 Zstd 检查含 TCP、命名管道两种载体，正向、回调两个方向，以及 raw、requests、responses、both、random、small 六种模式。24 个测量点各跑 5 轮，每轮预热 16 次、验证 128 次，每框架共 15,360 次计时调用。

以 TCP 正向的可压缩负载为例，单轮请求与响应的字节数中位数从 raw 的 1,054,080 与 1,052,288 降至 both 的 8,832 与 7,040。对应的 P99 中位数在 .NET 10 从 241.2 变为 347.8 μs，在 .NET 11 从 376.5 变为 610.1 μs。该场景节省了传输字节，尾延迟上升。这些绝对值仅描述本次测量。

## 证据边界

离线演练清单的 24 个库与符号文件摘要与原包一致，另列 CLI。演练记录包含 25 个单项缺口、24 个中断位置、三类冲突和重复时零补发。消费者 ZIP 未含 CLI 实物。演练使用未签名本地镜像，`releaseEvidence=false`。

[会话作业](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/job/164564173814)的完整文本日志记录 1,980 项通过，耗时 4 分 9.837 秒。但该作业将五组测试写入同一个目录，最后的 NativeAOT 互操作测试覆盖了完整逐例报告。归档只含这一条通过的用例。将该报告与 1,980 个用例核对时验证器明确拒绝。三平台的逐例数字来自上表独立的 Nightly。后续 PR 作业按组分开存档，以用例 ID、显示名称和执行轨迹分别核对五份报告。

同一作业的 `telemetry.json` 和 `compression.json` 与各自重放结果一致。观测的每调用分配中位数在关闭监听器、仅 Meter、Meter 加全部 Activity 三种配置下分别为 1,378.09、1,958.57、3,833.85 字节。压缩另有 24 个测量点，和上文的包测量分开计算。

本文未验收整次 Nightly 的长稳或混沌任务。上述结果只适用于表中提交，不转用于后续修复、正式标签批次、签名或发布验收。

## 原始工件与 SHA-256

下表按实际下载的 ZIP 字节逐件核对 GitHub 工件摘要。前四项来自 Nightly，其余来自 PR。

| 工件 | ZIP SHA-256 |
|---|---|
| [tunit-Linux-53142818315-1](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/artifacts/18403546725) | `bb7a8ef242667c45fd90ecb65a024483c2f86758461c545b0fd49e355da95e24` |
| [tunit-Windows-53142818315-1](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/artifacts/18403796343) | `a842b48fa9bafd13a18834adb8a80027253158837b6f930d48ef205ded7e9f22` |
| [tunit-isolated-Linux-53142818315-1](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/artifacts/18402629424) | `dc0bbb26fd27dee037c23478d776c259a7143c2aeb76b5bf774000dd386d943d` |
| [tunit-macOS-53142818315-1](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/artifacts/18403688087) | `a8fd0468012277395d91180ef215b06751fb08c6cf792e6d9baf0d8e4649b339` |
| [quic-ubuntu-24.04-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403122261) | `b32139110fd058a8c5a1df72cc216ece2081c3baa2ab3c634e7835b3a4eb095c` |
| [quic-ubuntu-24.04-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402772144) | `8f95450327317acc4495a826e900e4f76ee1e31dbbbcbda7f8131636edf718e1` |
| [quic-windows-2025-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402963276) | `32c9ca8f54918072ec3421f13a49503136f7cbf58ca99578d94b5885284f7f39` |
| [quic-windows-2025-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403500939) | `6f79a2b04cad313dcb37a3f0d015104008dd517d3f2704b8ec12601447b51105` |
| [v5-codecs-macos-15](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403940226) | `4b15e73da3cd3feb5d42ead02cff88370440932925e5c16d1b63aaf6da751fba` |
| [v5-codecs-ubuntu-24.04](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402872758) | `85078414c18a0d650db7546fe6d4d5d8de050a4731ac82e206296d5e3b651614` |
| [v5-consumer-packages](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402724987) | `b0a075e4fb0015baa6969026da61c25892d7d1b58ad02c85a55fc7c0ac71aa37` |
| [v5-dynamic-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402863122) | `296099b863f6d98bbbe2ba4620cd704d4cbf13911f0e2a464f60ba66e0d1785f` |
| [v5-dynamic-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402388393) | `def1ad290020cf63e90ad053f3ca9f51570db252678cfdc6fd142acea19584f3` |
| [v5-node-footprint-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403402377) | `c179ed1d511a9b2c1f2c710426fff1f4f578c52fdacd59ff9debfb88a04ef733` |
| [v5-node-footprint-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402947108) | `04dfef25512e6369b3c3f19a269b2faa882d5e3c61377a89f3986fe2ac2a1c29` |
| [v5-offline-rehearsal](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403710706) | `53607568ada06153caa1e46b7610afcac37191676e3b5913e17db1d6c96a8043` |
| [v5-public-api](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402284341) | `c9380c22d7ca20fabdb9bc97d866eedc41f24f46b7600274e3b56f521f73990b` |
| [v5-stream-matrix-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18402523374) | `41a20b7461ac24b9b79d5893acbde4813612c109cc35dbc3744e1b4ea6a45368` |
| [v5-stream-matrix-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403007205) | `33697416d4fe67e2e1ae320cdd95d03052878668c8ab5377475489f1df0443ac` |
| [v5-transports-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403122255) | `3cecd21e3f15ce4b269bbdb0251432d13b30266f78e51db010dc80f565944d31` |
| [v5-transports-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403301973) | `e808ffc67357872bd0cda68af7fd217cdfd81b3708c619a0476c716c2c3b03c2` |
| [v5-integration-results](https://github.com/SunSi12138/SharpLink/actions/runs/53142805571/artifacts/18403630734) | `4fde762ba6f501028c1c85a0fd30e498a09fc821dff2de7fc51c5c508006e2ac` |

## Windows 修复后的独立记录

[下一次 PR 运行](https://github.com/SunSi12138/SharpLink/actions/runs/53144318832)的分支头为 `0a60a0c169098b379d3ef56fd6403ad30e2302c5`，检出合并提交 `33df53a02f1487879dfd21370e841608f44fd053`。11 个作业全部成功。以下四份压缩包均重新核对所属运行、分支头和 SHA-256。逐行验证 7 种传输的进程内与跨进程记录各一次，全部符合帧头、长度、超长拒绝、前缀、压力取消和拆除断言，另有各自的 QUIC 完成行。两项 Windows 失败已在本次复测通过。

| 工件 | 有效记录 | ZIP SHA-256 |
|---|---:|---|
| [quic-ubuntu-24.04-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53144318832/artifacts/18403184873) | 14/14 | `2fa48b1d4c1f1c888e811118a9f3d91ad28ed238735eec9c9d174f61f2d10e55` |
| [quic-ubuntu-24.04-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53144318832/artifacts/18403392628) | 14/14 | `17a38f68b9e6f776f6cdfe40453159ceeb7b859afcfe422ffb2533bf133ae9cd` |
| [quic-windows-2025-net10.0](https://github.com/SunSi12138/SharpLink/actions/runs/53144318832/artifacts/18403508649) | 14/14 | `6ebf0c977768a662e3092bac043eb1be6f317c328c4f26f3e4d343179f4668a4` |
| [quic-windows-2025-net11.0](https://github.com/SunSi12138/SharpLink/actions/runs/53144318832/artifacts/18402304633) | 14/14 | `1eda7991e8fa0ee9f5ac9c9625a50f15bc1bfc82edb9e83b7f9583a74f90afa8` |

## 后续完成的一小时长稳

[Nightly 53142818315](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315) 第 1 次尝试以 `69b8d2bd5ce2f737e2a80eaa2d7e71a63706eb3c` 运行。三项作业均成功，记录的实际时长均在各自的步骤时间内。离线核对工件 ZIP 的 SHA-256、提交、运行号与尝试号，再用该提交的 `eng/release_promotion.py` 中的 `hosted_soaks` 回放。

| 传输 | 实际秒数 | 成功 | 预期失败 | 意外失败 | 未观察到的任务异常 | 重启 |
|---|---:|---:|---:|---:|---:|---:|
| [TCP](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221355) | 3,600.2503126 | 44,261,066 | 8,989,731 | 0 | 0 | 59 |
| [共享内存](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221397) | 3,600.2505077 | 45,172,499 | 9,183,201 | 0 | 0 | 59 |

两种传输各有六类操作。均通过内存采样核对，排空后活动连接、活动调用、待处理请求、活动流和发送队列字节均为 0。客户端和服务端错误列表均为空。

[生成 ABI 动态模块](https://github.com/SunSi12138/SharpLink/actions/runs/53142818315/job/164564221362) 运行 3,602 秒。按发现清单逐进程回放 265 轮、2,650 个进程，包含 26,500 次客户端注册替换、265 次先发布新路由再排空旧代、1,325 次流退出、265 次拒绝注册和 530 次框架引用卸载。

| 工件 ID | ZIP SHA-256 |
|---|---|
| 18405357764 | `b50fe54b64b8552e1903cd15d649352a09aca1e6711f692461db4bd2c142d94a` |
| 18405208268 | `c129268d530bac682a9a8b8fab8b300b20e1620adf1a9465b043d91a23ac1b94` |
| 18406310442 | `75d27a912f9fb071db613f8c53b69e5f31bea151c9604ad6a9adcec6532eaa51` |

此次选择一小时长稳，常规混沌作业跳过。这三项与 RC 单进程 Node 混合负载各有独立门禁，不能相互替代或折算时长。
