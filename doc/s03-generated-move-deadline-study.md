# S03：generated MoveNext 的每流 deadline 与可复用等待实验

> **当前产品修正：** 下文 A/R1 的每流取消注册与分配数据是历史实验，不代表最终实现。独立审核发现第二次 pending MoveNext 的应用取消回调可能在 LIFO 顺序中阻塞过早注册的框架回调。修正版保留每流 deadline/timer 和可复用 readiness，但在每个真正 pending 的 MoveNext 返回后注册原 lifetime token，并在逻辑 claim 后注销，不改变物理 tail 所有权。新增回归测试要求应用回调仍阻塞时，等待已经带原 lifetime token 退出。当前完整 UnitTests census 为 2328，lease 注入控制仍为 8（合计 2336）。


日期：2026-12-01。关联 [#1001 S03](https://github.com/SunSi12138/SharpLink/issues/1001) 与 [PR #1024](https://github.com/SunSi12138/SharpLink/pull/1024)。

本轮交付两个可独立比较的实验：A 共享每流 deadline 控制资源，R1 在 A 上复用逻辑 readiness。两者都保留原 `AsTask()` 和 physical Task，send 路径不变。组件证据支持继续评估 R1；完整仓库构建、stock TUnit、真实 generated TCP、QPS/P99 和完整 S03 验收仍未通过，不能以这里的数字替代。

## 1. 冻结版本与比较范围

| 角色 | 精确 commit | Tree |
| --- | --- | --- |
| B0：#1024 当前候选基线 | `cf52cefa70b80a3468e91c86bbd32cd12a1afc09` | `c23f615b8f2721bf1b61de1681d7c22c64b273f6` |
| A：每流共享控制资源，修正收尾顺序 | `9b4a86579b257d40ef6f32d342d112e644250eb2` | `44eeacef228c32a82dc780a93ad1b374285d0d6e` |
| R1：A + 可复用 readiness，保留 Task | `07a981fc312c8c9ab4ee0243e12f5f4a8eb387a6` | `2469ca2d61cd1e99c62de473dac6661a44093b24` |

本地实验分支保留以上测量身份。提交到 #1024 时，A 与 R1 被整理为两个连续提交；对应 Git tree 与原始被测 tree 完全一致，原始测量日志继续记录原 SHA。

| 已发布阶段 | GitHub 可获取的等价 commit | 与被测 tree 比较 |
| --- | --- | --- |
| A | `444c6b575eed05e8918b406ecf7ef7008fa31aaa` | 等于 `44eeacef228c32a82dc780a93ad1b374285d0d6e` |
| R1 | `83de8e7fae995f09701e917399bb5f17d980052f` | 等于 `2469ca2d61cd1e99c62de473dac6661a44093b24` |

A 与 R1 采用相同的 early-close 修正；A/R1 bridge 的生产差异仅是 timed MoveNext 的等待接口。后续工具、证据、文档和 dev 同步提交不重标这些测量。#1024 的整合版本还同步 `dev@95b4837475b643d21ef610ba56cb26804d07ee29`；该 dev 增量只改 generator 及其独立测试，不改变本轮等待源码和 UnitTests census。下方复现命令使用 GitHub 可获取的等价提交。

#1024 历史真实 TCP 结果 `1,354.64 → 1,051.76 B/item` 属于原 PR 的测量版本与负载。本轮没有新的真实 TCP 测量，不能把本轮组件节省量从 `1,051.76` 中相减，也不能把该历史结果改标为这三个冻结版本的结果。

## 2. 两个实验分别移除什么

| 等待组织 | B0 | A | R1 |
| --- | --- | --- | --- |
| 原 MoveNext 的 `AsTask()` | 保留 | 保留 | 保留 |
| deadline signal / timer / cancellation registration | 每个 pending item | 每流懒初始化一次 | 每流懒初始化一次 |
| `WhenAny` | 每项 | 每项 | 移除 |
| helper 的逐项 async 等待状态 | 每项 | 每项 | 用每流 readiness 取代 |
| source Task 的完成通知与调度 | 保留 | 保留 | 保留，使用缓存 callback |
| physical-tail owner 与源结果 | 原 Task | 同一个原 Task | 同一个原 Task |
| send deadline 等待 | 原实现 | 原实现 | 原实现 |

A 的低风险收益是把控制资源从 O(items) 改为 O(streams)。R1 的增量收益来自去掉逐项 `WhenAny` 和 helper 的异步等待状态。它们都不是“整个 RPC 零分配”：R1 仍有 AsTask 适配、源 Task continuation/调度以及每流 owner 成本。

`GeneratedMoveDeadlineScope` 由一个串行 generated output pump 独占，不跨流池化。首次真正 pending 的 timed MoveNext 才初始化控制资源；构造 owner 本身不创建 timer/registration。同步成功和 untimed 分支继续使用原 pump 快路径。timer 使用原始 `RpcDeadline`，仅按剩余时间重臂同一 timer；不会为新 item 重新起算预算。

## 3. 保持的不变量

| 不变量 | 具体约束与实现 |
| --- | --- |
| 取消身份 | scope 不新增逐项或共享 linked CTS；pump 原有的每流 linked CTS 保留。等待取消使用原 helper 接收的 `lifetimeCancellation.Token`，不是另造 token。source Task 已完成且原 deadline 尚未到期时，传播其原异常或源取消 token。这个 lifetime token 本来就可能不同于外部 caller token。 |
| 原始 deadline | owner 捕获 pump 已取得的 `RpcDeadline` / `TimeProvider`。结果领取时重新检查该绝对 deadline，timer 回调是否及时运行不决定过期语义。预先取消与 timer 创建推进时钟的顺序保持原 helper 的优先级。 |
| 唯一消费 | 对原 MoveNext ValueTask 调用一次 AsTask；Task 适配器仍是其唯一消费者。R1 的 readiness 是另一个中性 ValueTask，只允许一次注册和消费，不承载源结果或异常。 |
| 仲裁位置 | source/cancellation/timer callback 只发布 readiness。R1 由 pump 恢复后调用 `Claim(source)`；A 仍在 async helper 恢复后仲裁。两者都基于原 deadline 和原 Task 实际状态，不按 callback 先到顺序直接选业务终态。 |
| 非合作源 | 逻辑取消/超时不表示源已物理退出。原 Task 仍被 retain 到原 physical tail；scope.Dispose 不取消、不消费、不等待这个 Task。 |
| Dispose 顺序 | 正常 finally 收尾、已无后续逻辑等待时，先关闭控制 timer/registration，再执行原 lifetime cancellation。timeout 分支中原有的提前 Cancel 仍在进入 finally 前发生。有物理 work 时仍待其真实退出，再调用 enumerator.DisposeAsync，最后释放 lifetime CTS。 |
| EOF 遇到 deadline | 即使无 pending work，仍保留 `Retain(Task.CompletedTask) → deferDisposal → Seal`，让有同步阻塞前缀的 DisposeAsync 在原 tail 的异步交接之后执行。 |
| 应用取消观察者 | scope 只注销自己的 registration，不释放 lifetime CTS，也不移除枚举器自己的注册。新增断言验证应用 cancellation observer 仍执行。 |

### R1 的复用边界

R1 使用 `ManualResetValueTaskSourceCore<bool>` 表示中性 readiness，并实现非泛型 `IValueTaskSource`。`GetResult` 不在一个报告成功的 readiness 上暗中抛业务取消；业务结果由后续 Claim 和原 Task 给出。

源通知、publication、GetResult、Reset 使用同一 gate。只有 source callback 自己清除 `_sourceCallbackPending`；`Task.IsCompleted` 不意味着 callback 已退出。控制信号对整条流是 sticky 的，因此控制唤醒后不会再次挂起一个可被旧 source callback 污染的新等待。

普通 `ConfigureAwait(false)` 分支使用可复用 `IThreadPoolWorkItem` 调用 consumer。work item 在调用 continuation 前复制并清空自己的字段，调用后不再访问 owner；source callback 也在离开 publication gate 后不再读写下一代字段。其他 context flags 通过 core 的标准 continuation 路径保留 ExecutionContext / SynchronizationContext 行为。owner 不跨流回池，关闭后的迟到 callback 不能命中另一个流。

R2（去掉 AsTask）没有实现。它需要独立处理 Task-backed 与 IValueTaskSource-backed 的完成可见性、唯一 GetResult、迟到 callback 的物理持有和回收条件；不能直接把 R1 的通知 callback 当作物理退出证明。

## 4. 正常收尾中发现并修正的短流回退

第一版 A/R1 直到最外层 finally 才关闭共享 registration。正常流结束也会取消 lifetime；此时该 registration 仍活跃，已经没有消费者的 shared signal 仍进入取消终态，增加约 **80 B/stream**。每流一项时，A 从基线约 `936.06` 上升到 `1,016.06 B/item`。

修正同时应用于 A 和 R1：在内层 finally、逻辑 Move/send 等待均已结束后，先 Dispose scope，再由嵌套 finally 必定执行原 lifetime cancellation 和 enumerator defer/Dispose。最外层仍保留幂等 scope close，并用 finally 保证 tail.Seal 或 lifetime CTS.Dispose。scope.Dispose 抛错也不会跳过这些物理收尾步骤。

| 每流一项，source-backed | B0 median | A median | R1 median |
| --- | ---: | ---: | ---: |
| 收尾修正前 | 936.06 | 1,016.06 | 912.16 |
| 收尾修正后 | 936.06 | 936.08 | 832.23 |

单位均为 B/item；短流里也等于 B/stream。A 修正后的微小差值落在同批基线样本波动内，不解释为显著回退或收益。前后采用各自精确记录的 probe；旧 probe 的源文件已按原 hash 保留。差异仅为 early-close 分支和零项 timer oracle，所有非零 profile 的其余计量逻辑相同。

## 5. 最终组件测量

环境：SDK `10.0.102`，runtime `10.0.2`，Debian 13 / Linux x64，Workstation GC，优化编译，TieredCompilation 关闭，runtime roll-forward 关闭。每个样本在独立进程中运行，样本进程串行执行。source-backed 32 项主 profile 先做 B0/B0 噪声对照，再做 B0/A、A/R1 交错比较和 B0/R1 总体比较。

计量使用 `GC.GetTotalAllocatedBytes(precise: true)` 的全进程差值。包括每流 CTS/scope、正常关闭时的 lifetime cancellation、source/Task adapter、producer scheduling 及共同等待 harness；没有扣除 fixture 成本。warmup、一次性 driver/provider 初始化、进程启动、结果 JSON 序列化在窗口外。

producer 必须等 consumer 已真实注册 continuation 后才可发布完成。每个 pending profile 的 `consumerRegistrations`、`physicalOperationsRetired` 都必须等于操作数；source-backed 还要求 `sourceGetResultCalls` 恰好等于操作数。timer 创建次数由真实 TimeProvider 的薄统计入口记录，不为每个 timer 加包装对象。

| Profile | streams × items | B0 median | A median | R1 median | B0/A/R1 进程数 |
| --- | ---: | ---: | ---: | ---: | ---: |
| source-backed，timed pending | 1,024 × 32 | 750.04 | 364.29 | 142.32 | 8 / 8 / 6 |
| Task-backed，timed pending | 1,024 × 32 | 758.01 | 372.26 | 158.37 | 4 / 2 / 2 |
| source-backed，单项短流 | 32,768 × 1 | 936.06 | 936.08 | 832.23 | 4 / 2 / 2 |
| source-backed，长流 | 64 × 512 | 744.40 | 345.28 | 121.44 | 4 / 2 / 2 |
| 组件空批次 | 1,024 × 0 | 48 B/stream | 48 B/stream | 48 B/stream | 4 / 2 / 2 |

前四行单位 B/item，每个样本 32,768 次物理操作。空批次不计算 B/item，仍包含每流 CTS；它不是完整空 RPC 流的建关流成本。

主 profile 的完整范围：B0 `750.0093–750.0422`，A `364.2595–364.3252`，R1 `142.2859–142.3635 B/item`。对应 timer 数为 `32,768 → 1,024 → 1,024`；每流 512 项时为 `32,768 → 64 → 64`；单项短流均为 `32,768`；空批次均为 0。所有最终样本的注册、消费和 timer oracle 均通过。

当前 probe SHA-256 为 `49125e0ed3b4e0948e8900ce93afb159c42ea93230773ed7f62fea46b8bd1019`。五个最终 profile 均使用这份完全相同的 C# probe。未取整数字和每个独立进程见 [statistics.json](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence/2026-12-01/statistics.json) 与 [主 profile 原始样本](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence/2026-12-01/allocations/source-32-final.json)。

### 组件结论的适用范围

probe 的公共 awaiter 用缓存 Action 在 consumer 注册后释放 producer，不等同于 generated pump 直接 await 时的 `IAsyncStateMachineBox` 特判。它直接编译选定等待源码，不执行整个 bridge、enumerator EOF/DisposeAsync、send、transport 或非合作 physical tail。因此数字用于比较冻结版本的等待组织，不能作为产品净分配或真实 TCP 的预测值。

R1 仍保留 source Task 的 continuation 成本，也可能增加一次通知调度。减少分配不自动意味着吞吐或 P99 改善。这里没有时间性能结论，没有零分配结论，也没有修改现有 allocation budget。

## 6. 正确性验证与尚未通过的门槛

下表保留本地组件实验收尾时的记录。新增提交的原生 CI 状态以 #1024 当前 head 的 GitHub Actions 记录为准。

| 检查 | 结果 | 范围 |
| --- | --- | --- |
| A 最终组件验证 | 21/21 PASS，0 warning / 0 error | 16 个共享 deadline 案例 + 原 race 1 个 + 原 physical-tail 4 个 |
| R1 最终组件验证 | 30/30 PASS，0 warning / 0 error | 上述 21 个 + 可复用 waiter 9 个 |
| 测试计数 runner 自身测试 | 6 PASS | 计数脚本，非 full suite discovery |
| maintainability verifier 自身测试 | 6 PASS | verifier 自身，非完整债务门禁 |
| 生产项目引用边界 | PASS | 实际评估 10 projects、15 declarations、15 active references |
| diff 空白检查 | PASS | 冻结代码 diff |
| send 区块、physical-tail 源码一致性 | PASS | 三个冻结 ref 的原始 bytes 比较 |
| stock Release build / restore | BLOCKED | NuGet migration mutex 的 `/tmp/` 缺失，未进入编译 |
| stock TUnit、完整 analyzer/ABI/generator 验证 | NOT_RUN | 不能从窄编译推断 |
| 真实 generated TCP、正式 QPS/P99 | NOT_RUN | 需要正常构建环境和独立负载证据 |

组件测试使用直接 Roslyn 编译的原源码、原测试方法及仅用于发现的 Test/Arguments attribute stubs。它们顺序执行，保留逐 case 结果、完整命令、编译及运行日志、compiler/reference pack/source 的 SHA-256，并验证运行前后源码未变。桥接文件不在这套窄编译集合中，接线目前只有静态审查，仍须完整编译和真实集成测试。

R1 新增案例覆盖实际 Task 已完成但 callback 被阻塞时的成功/异常/源取消身份、publication 与 Reset 交叉、旧 callback 尾声、stale/double consumption、跨流迟到 callback 隔离、源 ValueTask 单次注册/消费，以及 context flags。负断言本身不作为完整互斥证明；它与后续确定性屏障及源码中最后一次 owner 访问审查共同构成证据。

完整 Linux suite 的声明 census 从 B0 的 2,300 增至 A 的 2,316、R1 的 2,325；有 8 个注入控制的 lease runner 对应 2,324 / 2,333。更新的是新增参数化案例的精确期望，没有减少既有控制。尚未运行 stock discovery，不能把声明计数写成 full suite 已通过。

实际构建命令 `dotnet build Sharplink.slnx -c Release -m:1 /nodeReuse:false` 在 .NET 首次配置阶段退出 1：`NuGet-Migrations` named mutex 调用 `stat("/tmp/")` 返回 `ENOENT`。没有改变外部目录或伪造 migration 状态。完整日志见 [stock-release-build/stderr.txt](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence/2026-12-01/gates-final/stock-release-build/stderr.txt)。

[源码一致性证据](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence/2026-12-01/gates-final/source-parity.json) 记录 send 区块 1,673 bytes、SHA-256 `1811e4fbe6b7064300812152a1602a120799b810b8c419a42d44d7a96409c4e1`；physical-tail 全文件 2,764 bytes、SHA-256 `e335dde5ef56f80f834ef856841cc53e71ce2e2d54075fc4ef851467a6648bfe`，三版均一致。

## 7. 保留的失败与修正记录

全部证据索引见 [index.json](https://github.com/SunSi12138/SharpLink/blob/2d9f23009d81fba0cc4e1e7d81b8ceed0f1d1d35/eng/generated-move-deadline-study/evidence/2026-12-01/index.json)。原始数字、日志和失败没有被后续成功样本覆盖。部分日志、response file 和 send 区块使用可逆 JSON text envelope 保存原字节；`sourceSha256` 可核对解码内容，未标准化空白。

- `A-source` 是已废弃的早期探索：未覆盖正常 lifetime cancellation，且未保证消费 continuation 已注册。它保留用于审计，不参与最终结论。
- `source-*-verified` / `task-32-verified` 使用已修正注册/关闭计量的旧版本，包含 A 短流约 80 B/stream 回退；最终版本另存为 `*-final`。
- 第一轮 R1 组件测试 29/30 通过。失败来自测试的手工 SynchronizationContext 队列未保存 Post 时的 ExecutionContext；独立 core probe 复现后修正测试的 context 实现，没有修改生产语义或放宽断言。最终为 30/30。
- 第一轮 A 编译把 `/noconfig` 放入 response file，产生 CS2023。之后改为编译器命令行参数，最终两版均为零警告。
- 第一轮零项控制错误地期待每流创建一个 timer，导致 A 的 probe oracle 失败；已改为零项期待 0，最终三版均为 0。没有把该计量程序错误记为产品回归，也没有删除失败记录。
- 修正前 completed / untimed 控制结果也保留，未冒充最终 ref 的重新测量。

## 8. 复现本轮组件实验

工具入口：[run.py](../eng/generated-move-deadline-study/run.py) 与 [validate-components.py](../eng/generated-move-deadline-study/validate-components.py)。两者拒绝覆盖现有输出。SDK 参数应指向实际 SDK 版本目录，不是其安装根目录；validator 另外支持只含一个 SDK 的安装根目录。

在包含 B0 与两个 GitHub 等价 commit 的 checkout 中，替换本机工具路径后运行：

```bash
S03_DOTNET=/path/to/dotnet/dotnet
S03_SDK=/path/to/dotnet/sdk/10.0.102
python3 eng/generated-move-deadline-study/run.py \
  --dotnet "$S03_DOTNET" --sdk-root "$S03_SDK" --runtime-version 10.0.2 \
  --ref baseline=cf52cefa70b80a3468e91c86bbd32cd12a1afc09 \
  --ref shared=444c6b575eed05e8918b406ecf7ef7008fa31aaa \
  --ref reusable=83de8e7fae995f09701e917399bb5f17d980052f \
  --order baseline,baseline,baseline,shared,shared,baseline,shared,baseline,baseline,shared,shared,reusable,reusable,shared,reusable,shared,shared,reusable,baseline,reusable,reusable,baseline \
  --source source --streams 1024 --items 32 \
  --output artifacts/generated-move-deadline-study/replay-source-32
```

其余 profile 采用 `baseline,baseline,baseline,shared,reusable,reusable,shared,baseline` 顺序。Task-backed 改为 `--source task`；短流改为 `--streams 32768 --items 1`；长流改为 `--streams 64 --items 512`；空批次改为 `--streams 1024 --items 0`。每次使用不同输出目录，且不要并行运行测量进程。

脚本从精确 git ref 提取源码并记录 commit/tree/source hash。bridge 文件只用于保存范围和选择清理模型，不进入 probe 的编译集合。`EARLY_CLOSE` 的源码字符串检测已经针对本轮冻结 ref 审查；未来源码结构变化必须重新核对，不能将其当作通用语义检测器。

R1 的组件验证也固定到独立 worktree：

```bash
git worktree add --detach ../SharpLink-S03-R1 83de8e7fae995f09701e917399bb5f17d980052f
python3 eng/generated-move-deadline-study/validate-components.py \
  --repository ../SharpLink-S03-R1 \
  --dotnet "$S03_DOTNET" --sdk-root "$S03_SDK" --runtime-version 10.0.2 \
  --expected-cases 30 --output artifacts/generated-move-deadline-study/replay-components-R1
```

A 使用独立 worktree，避免切换主工具目录：

```bash
git worktree add --detach ../SharpLink-S03-A 444c6b575eed05e8918b406ecf7ef7008fa31aaa
python3 eng/generated-move-deadline-study/validate-components.py \
  --repository ../SharpLink-S03-A \
  --dotnet "$S03_DOTNET" --sdk-root "$S03_SDK" --runtime-version 10.0.2 \
  --expected-cases 21 --output artifacts/generated-move-deadline-study/replay-components-A
```

这是受限环境的组件复现方法。正常环境应首先执行仓库原有构建、测试及门禁，不能以本工具替换它们。

## 9. 下一轮独立验收

1. **完整构建和集成语义。** 在正常 SDK 环境对三个干净精确 ref 构建，运行 stock TUnit、analyzers、ABI/generator、maintainability 及既有 required gates。重点执行生成 bridge 中的取消身份、冻结 deadline、非合作 MoveNext、EOF deadline 和具有同步 Dispose 前缀的完整流案例。
2. **真实 TCP 分配。** 使用相同 generated server-streaming/duplex fixture 分别做 B0/B0、B0/A、A/R1。固定 runtime、GC、payload、stream 长度、并发和 Session；同时记录成功项数、真正 pending 次数、源唯一消费以及物理 drain。总分配包含 logical 后的物理尾部，不扣空载控制，不把超时、错误、未排空或 Session 替换样本计作有效收益。M01 当前 Unary fixture 可以作旁路控制，不能代替这个 stream 实验。
3. **QPS/P99 单独评价。** 在不启用 allocation tracing 的独立进程中用原 stream 负载和原参数比较；R1 有额外通知调度的可能性，所以分配通过后仍须观察 CPU、QPS 与尾延迟。保持仓库既有矩阵和接受标准，局部 shard 不冒充全矩阵。
4. **R2 继续独立。** 仅当 R1 的产品收益成立且剩余 AsTask 确认值得优化时，才引入原 source 的可复用物理等待记录，并重新证明唯一消费、callback 退出与 owner 回收。不要将它夹入本轮 A/R1 diff。

推荐将 A 作为较小的可回退改动、R1 作为可单独否决的增量实验保留。当前证据足以说明两层分配来源可分离，并证明组件层的改善方向；尚不足以批准产品性能结论或关闭 S03。
