# RFC-530　基准、回归验证与版本发布

**设计提案**　｜　SharpLink 5.0　｜　[5.0 目录](./README.md)　｜　设计依赖　[RFC-526](./RFC-526-telemetry.md) · [RFC-527](./RFC-527-packages.md)

把版本隔离、并发回归、性能证据和发布审批纳入同一验收流程。

## 发布的最小证明

5.0 允许破坏 4.x API、ABI 和线协议。5.0 性能对比只使用 3.x 最后一个正式版 [v3.3.0](https://github.com/SunSi12138/SharpLink/commit/a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867)，固定提交 `a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`。4.x 不参加采样、对比、回归判定或补缺。记录一次完整重建与独立端点部署流程。发生回退时恢复整套应用、插件和配置，重新建立连接。不得以旧版客户端能否连接作为验收目标。

| 阶段 | 必交付的可复核结果 |
|---|---|
| Preview 1 | 单节点生命周期、Context 引用、发布竞争、停止和卸载屏障测试 |
| Preview 2 | 原生双向调用、协议向量、重入、绑定与所有流形态的故障矩阵 |
| Preview 3 | 独立包消费、Hosting、CLI、AOT、网关和动态执行对照 |
| RC | 公开 API、ABI 和协议表冻结，跨平台回归与长稳报告，记录所有跳过项 |
| GA | 同一次构建产物、变更清单、操作确认与已发布包身份核对 |

## 性能与资源基线

[同机比较工具及门禁](../../../eng/perf/v5/README.md)要求在同一硬件、核心绑定、SDK、GC、传输和消息定义下，分别运行各自版本的同版双端。保留原始样本与运行命令，预热和冷启动分离，至少五次交错测量。报告中位数与范围，输出吞吐、P50/P99/P99.9、CPU、分配、常驻内存和结果校验失败数。压测同时给出固定并发和固定到达率，后者从计划发出时计时。5.0 独有的工作量单列结果，基线记作 Unsupported。缺失项不生成相对变化。

- 256 B Unary 并发 1/8/128，分别不开和开启双向。增加双端同时回调、16 项短输出、128 项双工、1 MiB Echo、小队列和慢读者。
- 空闲连接分档测 1、1000、10000 条，记录每会话增量和上下文实际个数。更高规模单列硬件限制。常驻内存与模型估算不可混报。
- 建议初始复核线为相对对照吞吐下降超过 5% 或 P99 增长超过 10%。先复跑并归因，不能用一次噪声直接裁决。消息错序、错误成功、跨租户误投、重复业务执行和永久持有租约均阻断发布。
- RC 运行至少 24 小时混合负载，加轮换插件、短暂断连、解除订阅和回调排空。真实停止和空闲回落后核对资源基线，保留最后一个未清理对象的信息。

## 防止把候选当正式版发布

建议将当前 tag 触发验证和正式推送分成两个操作。验证过程只构建一次，产物清单绑定提交、包 ID、版本、摘要、符号和工具。预览版本永不进入稳定发布流程。正式晋升需显式选择已验证的运行和目标版本，核对提交与清单，再通过独立发布环境确认。禁止晋升时重建包。

发布前列出每个必需矩阵格的真实结论，工作流整体成功不覆盖单项失败。Unsupported、Skipped、Failed 分列，平台例外要记录原因和承诺范围。部分推送失败时先核对已存在的相同包和版本，发现内容不符立即停止；只补发仍缺失的同批产物。对错误版本、缺包、错误提交、重复触发和部分成功分别做无发布副作用的演练。

## 历史发布流程参考（不作性能对照）

- [.github/workflows/release-gate.yml](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/.github/workflows/release-gate.yml)
- [doc/ci-validation-tiers.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/ci-validation-tiers.md)
- [doc/releasing.md](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/doc/releasing.md)
- [eng/verify-release-boundary.py](https://github.com/SunSi12138/SharpLink/blob/v4.1.0/eng/verify-release-boundary.py)
