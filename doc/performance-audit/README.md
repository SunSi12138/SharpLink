# 历史性能实验索引

以下内容只归档当时的实验；不是现行预算、运行入口或性能承诺。提交固定到清理前的 dev。完整的失败日志、排除项、冻结条件和原始命令与成功结果一起保留，不依赖会过期的 Actions artifact。

| 原始快照 | 用途 |
| --- | --- |
| [doc/performance-audit/stack13](https://github.com/SunSi12138/SharpLink/tree/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/doc/performance-audit/stack13) | #630 历史 13 层候选及基准，不等于实际端到端收益。 |
| [doc/performance-audit/stack4](https://github.com/SunSi12138/SharpLink/tree/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/doc/performance-audit/stack4) | 历史分层提交（含 #636 后续）；保留微基准、未采纳项及适用边界。 |
| [eng/generated-move-deadline-study/evidence](https://github.com/SunSi12138/SharpLink/tree/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence) | [#1024](https://github.com/SunSi12138/SharpLink/pull/1024) 的 2026-12-01 组件实验全档，包含构建失败。当前语义和可运行复现命令见 [S03 说明](../s03-generated-move-deadline-study.md)。 |
| [run-132-macro.sh](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/run-132-macro.sh) | #132 的一次性固定核心宏基准；要按当时协议复现请检出该提交。 |
| [eng/native-version-negotiation-study](https://github.com/SunSi12138/SharpLink/tree/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/native-version-negotiation-study) | [#1002](https://github.com/SunSi12138/SharpLink/pull/1002) / #999 的 D3-N 研究记录，不替代现行协议文档。 |

正式分配门禁及负对照请使用 [eng/perf](../../eng/perf/README.md)。
