# 5.0 草稿 `58dd4ec1` 的验收记录

分支头为 `58dd4ec15e7e2e990ed4c563983a0ac32f68c637`。下列 GitHub 运行均为第一次尝试。公开 API 比对与打包回放通过。**桌面回归、移动端和性能未通过**。不同运行的成绩分开列出。

## 桌面与显式用例

[夜测 53159431473](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473) 使用分支头。下载逐例报告，对照签入的测试清单、发现文件和用例标识。以下数字为通过数与预期数。默认集没有跳过用例。

| 平台 | 单元 | 集成 | 生成器 | 负载工具 | 流负载工具 |
|---|---:|---:|---:|---:|---:|
| [Linux](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616403151) | 3,553/3,553 | 2,227/2,227 | 362/362 | 77/77 | 23/23 |
| [macOS](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616403137) | 3,553/3,553 | 2,227/2,227 | 362/362 | 77/77 | 23/23 |
| [Windows](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616403079) | 3,553/3,553 | 2,226/2,227 | 362/362 | 77/77 | 23/23 |
| 本机 Linux，两次命令覆盖五套程序集 | 3,553/3,553 | 2,226/2,227 | 362/362 | 77/77 | 23/23 |

Windows 与本机同一例 `StreamWithoutFirstCreditReleasesTheOnlyPermitAtItsDeadline` 在 `NodeV5UnreadAdmissionTests.cs` 第 38 行失败。收到 Pong 能证明读循环处理了 Ping，不能证明自定义时钟上的准入工作已运行。后续修订分别观察控制帧响应、排队状态和排队后的控制响应。桌面总检查器对该次 Windows 失败返回非零。保留原报告，后续成功需独立计数。

另外 7 个显式用例覆盖 33 个工作进程。托管 Linux 和本机分别复核，均通过。默认 6,242 个加显式 7 个，共 6,249 个不同用例。

## 构建、实包和会话

[PR 53159395791](https://github.com/SunSi12138/SharpLink/actions/runs/53159395791) 实际检出临时合并提交 `38c17675fd7d6d62ad1a959bc5f94dab60923501`。11 个作业通过，核验 19 份 ZIP 的大小和 SHA-256。包清单含 12 对库包和符号包。动态消费记录本身未包含工作流尝试号，工件元数据只能关联到该次运行。离线复核与 GitHub 作业的实际执行分列。

- PR 完整集成 2,227 项。Node、网关、Emit 和独立原生互读的报告依次有 617、135、4、1 项，存在重叠。macOS 和 Ubuntu 的独立编解码消费者分别完成 8 轮互读，每轮 23 组向量。
- .NET 10、11 各以同批四个包运行 A → B → 恢复 A。每个框架核对 58 条记录、24 次成功调用、4 次断开期间的拒绝、4 次旧固定代理拒绝、16 个本地会话标识和 6 个进程正常退出。StopAsync 后的会话计数在两个框架均为 `2,0,0,0,0,0`，DisposeAsync 后全部归零。
- 在 Windows 和 Ubuntu 的 .NET 10、11 四个环境中，每个环境各核对 14 条载体记录及 QUIC 成功标记。[项目引用测试](../../../../test/SharpLink.QuicTests/SharpLink.QuicTests.csproj)覆盖 TCP、TLS、QUIC、Unix 域套接字、命名管道、匿名管道和共享内存，每个载体均有进程内与独立进程两种模式。两平台的实包 QUIC 回显由[独立消费者](../../../../eng/verify-v5-consumers.py)另行执行。Ubuntu 分别重放 TCP/TLS、共享 QUIC、独占 QUIC 的回环和 netem 原始数据。回环内核丢包均为 0。按上述顺序，10 ms 延迟及 0.5% 丢包条件下，.NET 10 的稳态内核丢包为 15、5、29，.NET 11 为 20、9、41。
- 分支头的本机构建使用 SDK 11.0.101，两个目标框架分别导出完整公开 API，逐文件比对 `eng/public-api/5.0.0` 没有差异。

[桌面编解码运行 53159440033](https://github.com/SunSi12138/SharpLink/actions/runs/53159440033) 在 Linux、Windows、macOS 的 x64 和 ARM64 六个环境各重放 928 格，包含 896 个分段和 32 个逐字节用例。未将字节不同的表示重标为相同。

### 本机库包、工具包与独立端点回退

使用分支头 `58dd4ec1`、Linux x64 和 SDK 11.0.101。与上面的 PR 临时合并作业分开核算。本机记录没有工作流 ID 和尝试号。

- 同一份库包目录内有 12 个库包和 12 个符号包。两个目标框架均通过精确 API 和转发类型核对。验收工具的 51 个自测通过。库包与符号摘要清单的 SHA-256 为 `37ffbf56d178370f8e745ec543fb615ad0fd3a1b1a5f115640e175c4bac6840c`。
- 实际安装的 `SharpLink.Cli.5.0.0.nupkg` 的 SHA-256 为 `cedc35c74f47b38fa3c26e8323c69314867978c9055a82a8f468c1e38aa136ad`。离线验证通过。空镜像、缺包、摘要不符、提交或版本错误、重复操作、中断恢复和冲突等演练覆盖全部 25 个归档。演练使用本地未签名镜像，记录中 `releaseEvidence=false`。
- 两个框架各完成 13 组独立消费者检查，含实包 QUIC。SchemaModes 及 CLI 在线调用均通过。两次静态生成的 Schema 摘要都是 `898524685c2d0a1286197cda210037d381d8266ab689d2d42c6ff0b1414e3fac`。逐项检查了 64 位整数与字节、四种流式调用、唯一终态、错误输出隔离、超时和取消。输入错误、不可用、未知方法、调用错误、超时、取消的退出码依次为 2、3、4、5、6、130。
- 每个框架分别用 4 个同批库包独立构建两组端点，执行 A → B → 恢复 A。逐一复核 12 步构建、58 条事件、24 次成功调用、4 次断开期间拒绝、4 次旧固定代理拒绝、16 个本地会话标识和 6 个进程正常退出。StopAsync 与异步处置完成后的观测点分开记录。

| 框架 | StopAsync 后会话数 | DisposeAsync 后会话数 | 回执 SHA-256 |
|---|---|---|---|
| .NET 10 | `2,0,0,0,0,0` | `0,0,0,0,0,0` | `5a4a2722ae1603ab4edab003837a88c28a45968daa67612d65981e767530a4df` |
| .NET 11 | `2,0,0,0,1,0` | `0,0,0,0,0,0` | `9930a802c80e41e6fbe1bf8ec5f076103869cf5e17c24ef5736281a6eaf0cce1` |

本机留存的 `SharpLink-local-package-58dd4ec15e.tar.gz` 含 122 个文件及清单，归档 SHA-256 为 `5e5262baa5cfda88c4d50475770974316e83d60240f8cb77f7adfd3241a1ec9b`。解压后运行 `sha256sum -c evidence-58dd4ec1/pack-local.sha256` 复核内容。用下列命令重新读取回执、部署归档及本机库包。

```bash
python3 -B check_rollout209.py rollout-58dd4ec15e-a release-58dd4ec15e/artifacts/nuget \
  --commit 58dd4ec15e7e2e990ed4c563983a0ac32f68c637
```

## 移动端

[PR 移动接线](https://github.com/SunSi12138/SharpLink/actions/runs/53159396283) 和[移动证据](https://github.com/SunSi12138/SharpLink/actions/runs/53159395768) 均被取消。两个 Android 作业成功。实验性 iOS Intel 作业均在 Xcode 27.2 版本门槛处失败，未执行模拟器测试。

两次 ARM64 的结论均为取消。作业 [164616476127](https://github.com/SunSi12138/SharpLink/actions/runs/53159396283/job/164616476127) 的模拟器日志记录 `simctl launch` 超时，未生成语义报告。[164616487253](https://github.com/SunSi12138/SharpLink/actions/runs/53159395768/job/164616487253) 的语义检查步骤成功，但作业未成功结束。两者都不计通过。

## 托管一小时长稳

按夜测工件摘要、SHA、作业、尝试号和实际步骤时间检查，并用同提交的 `hosted_soaks` 复核。

| 作业 | 业务或测试时长（秒） | 核对结果 | ZIP SHA-256 |
|---|---:|---|---|
| [TCP](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616403077) | 3,600.251 | 43,758,453 次成功，8,888,296 次预期失败 | `053ce4a07525307ac603ba33d4f72bad8cc9101a03161e7b9d24a25b16dcb3b0` |
| [共享内存](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616403191) | 3,600.250 | 44,134,052 次成功，9,042,696 次预期失败 | `ef88b3bf013b8053760da7d5f2d88eec10dc064658386add983c06b4dfa4ec72` |
| [动态模块](https://github.com/SunSi12138/SharpLink/actions/runs/53159431473/job/164616402949) | 3,613 | 260 轮，2,600 个测试进程，26,000 次注册替换，520 次框架引用卸载 | `169ae5040383c1c0d61512129d882c52f7d1980c088eab1c6a54ccd0f06edc3b` |

前两项均执行 59 次重启，无意外失败或未观察任务异常。此模式跳过独立 chaos-soak。另一个本机 Node 进程在第 12 个检查点后中断，记录了 720.07 秒业务时间，缺少最终回执，不参与任何累计。

## 本机 Node 单进程一小时长稳

在相同的分支头重新启动独立进程，Linux x64、CPU 4、SDK 11.0.101、.NET 10.0.16。在新目录内运行 `dotnet eng/soak/bin/Release/net10.0/SharpLink.RcSoak.dll 3600 artifacts/rc-local-1h-58dd4ec15e`。进程号 2929，工作流和尝试号均为空。只计这一次完整运行。

- 60 个检查点记录了 3,600.406190 秒业务负载和 14.1860709 秒检查开销，共 3,614.5922609 秒。轮换、断开和回调排空各 60 次，双工、回调、退订和退订确认各 287,280 次。观察租约 2,298,360 次，完成会话 120 个。
- 两端均为 Stopped。错误、未释放租约、残留会话和两端的活跃数、排队数、身份分区、丢弃通知数全部为零。全部检查点的可回收上下文均未存活。
- 相对首轮空闲检查点，结束时托管内存增加 121,704 B，RSS 增加 19,451,904 B，句柄增加 13，线程数未变化。峰值分别为 468,328 B、103,436,288 B、104、12。
- 同提交 [验收工具](../../../../eng/release_promotion.py) 的 `validate_node_workload` 和 `validate_checkpoints` 通过。保留完整环境、DLL 摘要、构建日志、运行日志、逐轮 JSONL 和最终 JSON。归档 `SharpLink-local-node-1h-58dd4ec15e.tar.gz` 的 SHA-256 为 `5b3faf65189a9e75184b3e64b8b929c53aec65458ac46979faf1db220aaea0cb`。本机结果不代替托管候选的签收。

## 性能

同一候选在两台主机上各与 `v3.3.0`（`a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`）同机交错六轮。每台主机独立核对 264 份原始记录、完整 27 格和零跳过。两份检查器均返回 2。10 个只有候选支持的格子保留绝对值。每轮先算相对同轮对照的变化，再取中位数。禁止跨主机混算。

| 主机 | Passed | Review | Unsupported | 不限速 Unary × 128 吞吐变化 | 同格 P99 变化 |
|---|---:|---:|---:|---:|---:|
| [本机完整报告](58dd4ec1.md) | 10 | 7 | 10 | −24.66% | +103.00% |
| [托管机](https://github.com/SunSi12138/SharpLink/actions/runs/53159436246/job/164616417687) | 8 | 9 | 10 | −14.06% | +47.99% |

托管机工件 `18411085218` 的 ZIP SHA-256 为 `c4cd82a769d54dcb8c1921afcaf42baf611a4cd27712786ed8ed875f7a78d8e4`。该次六个 Unary 格均为 Review，另有不限速短输出、固定 50/s 双工及不限速 1 MiB 回显。吞吐下降超过 5% 或 P99 上升超过 10% 的复核线保持不变。
