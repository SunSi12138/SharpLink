# PR #1503 的桌面回归、会话报告和实包复核

| 第 1 次尝试 | 实际检出提交 | 已检查的范围 |
|---|---|---|
| [Nightly 53146563454](https://github.com/SunSi12138/SharpLink/actions/runs/53146563454) | 分支 `ab5a7f53657d1f004d7cb10d10b2c938f99571bc` | 三个桌面作业、Linux 隔离用例 |
| [PR 53146544613](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613) | 临时合并 `6f97e912f9cce5cfaa957fb7e395caa48b4592f2` | 11 个作业、18 份 ZIP |

工件元数据中的分支头均为 `ab5a7f53`。桌面用例与 PR 包分开核对。离线检查核验下载摘要、工件中的原始报告以及相应作业记录，不重新生成包。本文不对 Nightly 其他作业、后续提交或发布资格下结论。

## 桌面与隔离回归

[Linux](https://github.com/SunSi12138/SharpLink/actions/runs/53146563454/job/164576015032)、[Windows](https://github.com/SunSi12138/SharpLink/actions/runs/53146563454/job/164576014517)、[macOS](https://github.com/SunSi12138/SharpLink/actions/runs/53146563454/job/164576014308) 各通过 6,047 例。每平台单元 3,552、生成器 362、负载 77、流式负载 23、集成 2,033。三平台共执行 18,141 次。按 `eng/release_tests.py` 核对清单、原生报告和作业步骤时间，失败、跳过、取消、超时、flaky 均为零。Linux 另有 7 个显式用例，按 `eng/release_isolated.py` 重放 33 个隔离进程和收据中的 67 份文件。

[该提交的证据索引](https://github.com/SunSi12138/SharpLink/blob/ab5a7f53657d1f004d7cb10d10b2c938f99571bc/doc/rfc/5.0/TEST-EVIDENCE.md) 中 244 个链接匹配到 241 个不同的桌面测试方法，每个平台有 418 个不同的默认用例。逐行核对源码行号、测试方法和三平台发现结果中的 UID 集合。其余 54 个入口单列，包括独立程序、专用套件及脚本。相同用例可证明多个断言，不能跨行相加。匹配到用例仅说明测试确实执行，不能据此判定整份 RFC 已满足。

| RFC | 桌面方法链接 | 每个平台的不同默认用例 | 其他入口 |
|---|---:|---:|---:|
| 501 | 12 | 22 | 0 |
| 502 | 7 | 14 | 0 |
| 503 | 6 | 7 | 1 |
| 504 | 7 | 9 | 0 |
| 505 | 10 | 27 | 0 |
| 506 | 12 | 21 | 0 |
| 507 | 6 | 12 | 0 |
| 508 | 9 | 13 | 0 |
| 509 | 14 | 32 | 0 |
| 510 | 9 | 27 | 0 |
| 511 | 12 | 14 | 0 |
| 512 | 10 | 15 | 0 |
| 513 | 4 | 5 | 0 |
| 514 | 11 | 13 | 0 |
| 515 | 11 | 12 | 0 |
| 516 | 18 | 29 | 0 |
| 517 | 6 | 13 | 4 |
| 518 | 12 | 12 | 2 |
| 519 | 5 | 12 | 3 |
| 520 | 5 | 7 | 5 |
| 521 | 5 | 13 | 3 |
| 522 | 10 | 18 | 3 |
| 523 | 11 | 16 | 4 |
| 524 | 3 | 5 | 4 |
| 525 | 0 | 0 | 5 |
| 526 | 11 | 19 | 1 |
| 527 | 0 | 0 | 6 |
| 528 | 7 | 14 | 2 |
| 529 | 11 | 27 | 2 |
| 530 | 0 | 0 | 9 |

## PR 逐例报告

[会话作业](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164575948703) 将各次执行写入独立目录。分别从发现清单选出预期 UID 和显示名，再与该次执行结果匹配，并核对各次运行标识和时序。下表有重叠，不合计。先前 [69b8d2bd](69b8d2bd-ci.md) 遗失的逐例报告仍按缺失记录。

| 集合 | 通过 / 执行 | 原生报告 SHA-256 |
|---|---:|---|
| 全部集成 | 2,033 / 2,033 | `f721ea172300b448a1b900cd519cb5b4be20ccc50b8ea3b57199d16824ed53ba` |
| Node | 425 / 425 | `85d64d11bd1eb8c4afa4015ee3a9cb516e37fc72d8611d7290b38cc5c22d04b5` |
| 网关 | 133 / 133 | `67f99d6afe9e42d32165831c4d310fa4f5343dd4f200ec186556f25cbc6de841` |
| Emit | 4 / 4 | `a507ceb36825287fc153f939ce1f1c7e20fa79188110198b79e2c60e96bcdd44` |
| NativeAOT | 1 / 1 | `fdcc16023fefbf199c41b448e2a20379f039916a6eefccd346c445c72d769ba9` |

## 单接口发布

运行 53146544613 第一次尝试检出 PR 临时合并提交 `6f97e912`。[Linux x64](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/artifacts/18403669252) 和 [macOS Arm64](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/artifacts/18404787170) 的 `codecs.json` 各含四条 `singleService` 记录，分别为 .NET 10、11 的 JIT 和 NativeAOT。八条记录中，类型化单服务路径均读取组清单 0 次，准备桩、执行桩和调用实例各 1 次。另行调用程序集注册作对照，在 JIT 上返回 Created 并读取 4 次，在 NativeAOT 上返回 PlatformNotSupported 并读取 0 次。程序集登记的限制单列，不能据此推断 AOT 支持动态加载。

## 传输与打包

- Ubuntu 和 Windows 分别在 .NET 10、11 上验证 7 种传输后端。每个系统和框架组合有 14 条 TRANSPORT_PASS，含 QUIC 进程内、跨进程各 1 条，另有 1 条 QUIC_PASS 活连接记录。此前 Windows 的跨进程 TCP 部分写入问题在 [.NET 10](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164575948726) 和 [.NET 11](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164575948709) 上均通过复跑。回环和弱网对照仅在 Ubuntu 运行，两种框架分别对 TCP/TLS、共享 QUIC 父连接和独占 QUIC 父连接执行五轮轮换。
- [打包](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164575948690) 核对了 12 个 5.0.0 包及各自的符号包、27 个程序集和两个框架的 API 清单。另核对 Linux 和 macOS 编解码互读、动态客户端、流矩阵的原始数据及使用的包摘要。动态调用报告本身没有运行号与尝试号，仅能通过 ZIP 元数据关联运行。
- [.NET 10](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164577599341) 和 [.NET 11](https://github.com/SunSi12138/SharpLink/actions/runs/53146544613/job/164577599303) 的部署与压缩使用 `eng/release_measurements.py` 按作业步骤和实际包重放，结果与原始工件中的 `replay.json` 一致。下列为 Linux x64 部署字节数，排除符号。

| .NET | 部署方式 | 纯出站 | 纯入站 | 双向 |
|---|---|---:|---:|---:|
| 10.0 | 未裁剪 | 86,397,541 | 86,398,565 | 86,402,661 |
| 10.0 | NativeAOT | 8,017,384 | 8,021,080 | 8,350,504 |
| 11.0 | 未裁剪 | 88,071,716 | 88,072,740 | 88,076,836 |
| 11.0 | NativeAOT | 8,030,272 | 8,038,064 | 8,359,312 |

## 节点观测

同一会话作业中的绝对值。用原始记录复算各组中位数。没有将这组观测开销当作与 3.3.0 的跨版本比较。

| 观测配置 | 每秒调用数 | 每次分配字节 |
|---|---:|---:|
| `disabled` | 60,150.24 | 1,377.33 |
| `meter` | 56,832.77 | 1,961.36 |
| `meter-and-all-activities` | 47,984.47 | 3,832.83 |

## 桌面运行时互读

[手动运行 53151301756](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756) 对每种系统和架构分别使用 .NET 10 和 11 的 CoreCLR、NativeAOT 生成样本，再由四种执行方式依次互读。每台主机核对 4 × 4 × 58 = 928 个有向组合，含每种执行方式的自读。这里验证同一主机的运行时组合，未跨主机交换样本。

逐份比对作业结论、上传摘要、包内文件清单和摘要，检查提交、平台、运行时、样本文件与读端报告。5,568 个组合均能反序列化且逻辑相等，221 个组合的本地编码字节与生产端不同。5,376 个多字节样本的分段解码与逻辑比较也通过。单字节 Byte 和 ByteEnum 无内部分割点，192 条记录的两项分段结果均为空。

| 主机及作业 | 文件数（不含摘要清单） | 字节相同 | 字节不同且互读成功 | 工件及 ZIP SHA-256 |
|---|---:|---:|---:|---|
| [linux-x64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875643) | 283 | 894 | 34 | [18406815689](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18406815689) `bdda09ae94f1e3c6518b287c77078e077f73c402d8be4f6e1de934c675f8cb19` |
| [linux-arm64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875773) | 283 | 898 | 30 | [18405733168](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18405733168) `ab80a911a1b5aee8f722fc71f548d3f002701533d942dfecc4f56765211609b1` |
| [windows-x64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875670) | 283 | 878 | 50 | [18406552907](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18406552907) `1e525d43d2762129e7d7a8cd8cf432695502d659ed456de5447f0de3c8b98930` |
| [windows-arm64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875616) | 283 | 887 | 41 | [18405519083](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18405519083) `f03ff0e1be121733c175878238d649a71df2ed8b071186828cc2b3637d287185` |
| [macos-x64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875751) | 287 | 890 | 38 | [18407115437](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18407115437) `d92070f8caf2deaedcbbc4956c27be80a45e3b1f110b4e146861f6088d3fd22f` |
| [macos-arm64](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/job/164590875648) | 287 | 900 | 28 | [18406697095](https://github.com/SunSi12138/SharpLink/actions/runs/53151301756/artifacts/18406697095) `7161cb989a82de6fb44ab03f76c25a39c964490bc9fc88988c7e45af9a580513` |
