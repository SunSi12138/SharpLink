# 发布流程

本文定义 SharpLink `2.0` 及后续版本的正式发布门禁。发布对象必须是一个已提交、工作区干净且可由标签唯一定位的精确提交；RC 性能数字不能来自标签前后的近似版本。

## 版本与兼容性

- NuGet 包版本由 `VersionPrefix` 和可选的 `VersionSuffix` 组成。稳定版不设置后缀；预发布版本可使用例如 `rc7` 的后缀。
- `AssemblyVersion` 与 `FileVersion` 始终使用四段纯数字；预发布后缀只进入包版本和 `InformationalVersion`。
- 冻结前更新 `CHANGELOG.md`、包引用示例和迁移说明。公开 API、线协议、生成代码、契约 Manifest 或默认行为的变化必须明确标注兼容性。
- 5.0 使用 Protocol v4，minor 和最低兼容 minor 均为 0。Generated API 7 的精确标识为 `sharplink-5.0-api7-protocol4-schema-v1`，Schema 格式为 1。通过 `eng/verify-release-versions.py` 验证生成器与运行时的声明。
- 对照 `eng/release-versions.json` 中的发布提交、签名和 SHA-256 核对历史原件。保留历史发布清单供迁移审计；5.0 的包清单和公开 API 独立评审。候选包须核对实际 DLL、TFM、依赖和提交身份。
- 使用[隔离的真实包](../test/fixtures/protocol-v2-cross-version/README.md)验证候选自测、双向跨版本拒绝和 ABI 加载。历史 2.0.3、3.0.0 至 3.3.0、4.1.0 各自自测通过后，与 5.0 的混连应在业务派发前失败，5.0 宿主也应拒绝其生成物。发布前使用冻结构建的原始摘要，发布后重新下载签名包并用独立摘要复核。
- Release Gate 的 `pack` 任务还使用同批 NuGet 包，在 Linux JIT 的两个独立进程之间执行一次真实热换代。新旧服务实现分开构建；同一物理连接上，原代理恢复后调用新实现，已开始的请求由旧实现完成。应用释放 R1 后，检查其程序集及可收集加载上下文已经回收，新实现和无关 RPC 仍可调用。运行证据在 `packaged-coordination` 工件中；此项是功能门禁，不计入换代延迟或 NativeAOT 动态加载验收。

## 复核同批构建出处

先核对 Release Gate 的运行编号、尝试次数、冻结提交和工件摘要。下载同次成功的 `nuget-packages` 与 `packed-assembly-origin-<SHA>`，分别解出包目录和 `pack-origin.zip`，再将后者解压到空目录。内含编译时的 27 份原始 DLL（保留 `src/.../bin/Release` 路径）、24 个库包和符号文件的 `packages.sha256` 及 `provenance.json`。不要把包内 DLL 解到构建目录，也不要重新编译产品替代原件。

在同一提交只构建核对工具后执行以下命令，输出目录须为新路径。实包 ALC 检查也用同一包目录，不另打包。

```bash
dotnet build eng/SharpLink.PublicApi/SharpLink.PublicApi.csproj -c Release
python3 eng/verify-public-api.py "$packages" --audit-hashes "$origin/packages.sha256" \
  --commit "$sha" --build-root "$origin" --output "$audit"
```

## 冻结提交的验证

在干净工作区记录分支、完整提交 SHA、SDK/runtime、OS、架构和 CPU，然后依次完成：

1. 强制还原并执行非增量 Release 构建，要求零警告、零错误。
   Linux 须在本次构建上完成[三种观测模式的计数、分配及吞吐核验](../eng/perf/v5/README.md#观测开销)。验证作业保留 `telemetry-Linux-<运行编号>-<尝试次数>`，晋升复核使用同一次验证的原始记录及步骤时间。
2. 在 Linux、Windows、macOS 执行 net10.0 的 Generator、Unit、LoadTest、StreamLoadTest、Integration 全套测试。Integration 必须覆盖真实传输、TLS/mTLS、认证授权、取消、deadline、流式背压、接入控制、优雅排空和故障恢复。
   - `tunit-<平台>-<运行编号>-<尝试次数>` 保存五份独立发现清单与 TUnit 原生报告。每个普通用例的 ID、参数显示名、通过状态和执行轨迹必须一一对应，任何跳过均阻断发布。五个需专用输入的单元探针和两个需独立进程的集成探针带有 `[Explicit]`，必须出现在发现清单中，`receipt.json` 的 `explicitNotRun` 单列其 ID 和原因，不计作通过。晋升审计重新核对原件、提交、作业步骤和执行时间。
   - Linux 在默认套件之外运行 [显式探针驱动](../eng/release_isolated.py)。单独的 `tunit-isolated-Linux-<运行编号>-<尝试次数>` 工件覆盖 33 个独立进程，包括待处理请求及诊断 9 个、跨时区日期读写 20 个、分段与集合算法正确性各 1 个、隔离回收 2 个。每个进程须有唯一的 TUnit 实际执行记录。晋升时核对测试标识、提交、尝试次数、步骤时间及每份原始 JSON 的摘要，缺少任一格即拒绝。集合算法的进程内计时只用于单项诊断。跨版本性能验收只认同机的 v3.3.0 与 5.0。
   - 用例变更后，在 Release 构建完成的仓库根目录运行 `python3 -B eng/release_tests.py discover artifacts/new-discovery`，指定全新目录。比较新旧清单中的 `uid` 与 `displayName` 后，再评审并更新 [各套件的发现数和摘要](../eng/release-tests.json)，计数包括上述探针。CI 不会自动刷新基线。离线复核可将同一工件解压到新目录，指定原始 `GITHUB_SHA`、`GITHUB_RUN_ID`、`GITHUB_RUN_ATTEMPT`、`RUNNER_OS` 后运行 `python3 -B eng/release_tests.py check <目录>`，脚本会重算并核对已有收据。
3. 打包 12 个库和对应的符号，核对版本、依赖、仓库提交、XML 文档、portable PDB 和 SDK 内的生成器。`SharpLink.Cli` 单独打包为 .NET 工具。从 `sharplink-cli` 工件取工具包，与同次 `pack` 给出的 SHA-256 比对。按 [CLI 验收说明](cli.md)执行隔离安装、拉取和重新编译。
4. 使用空 NuGet 缓存执行 `SharpLink.PackageSmoke` 和 `python3 -B eng/verify-v5-consumers.py artifacts/nuget`，避免项目引用或开发机缓存掩盖缺包。
   - Linux 的 `v5-package-measurements` 必须分别通过 net10.0 和 net11.0 的[同批压缩与部署测量](../eng/perf/v5/README.md#同批候选包的压缩与部署测量)。每格保留 `measurements-<TFM>-<运行编号>-<尝试次数>`。只读演练、批准后的复核和发布确认均使用所选标签验证的原始工件。核对冻结包摘要和压缩探针实际加载的 DLL，重算 120 组压缩样本与三种拓扑在两种发布方式下的体积，逐项比对归档结果。缺件、错批、运行或步骤时间不匹配均阻断晋升。
5. 在支持的平台执行独立进程 SharedMemory NativeAOT 验证。`interop-smoke` 在 Linux 上另验同连接双向回调、NativeAOT 动态客户端、Python 与 Node.js 对托管和原生网关的调用。
   - 发布门禁还直接运行以实际包发布的 NativeAOT 消费者：三个桌面平台验证 TCP，Linux 加验 SharedMemory。两端清单必须与同一条认证连接的本地注册一致；静态代理须在正常拒绝动态注册后继续可用。运行记录保留在各平台的 `packaged-trim` 工件中。
6. 以下三项必需长稳在 GitHub Actions 托管 Linux 上运行。对同一冻结 SHA 手动运行 [Nightly Regression](../.github/workflows/nightly.yml)，同时设置 `release_soak: true` 和 `release_soak_1h: true`，核对三份工件中的提交和实际时长：
   - TCP 和 SharedMemory 并行各跑 60 分钟，每 2 分钟记录检查点。核对 `release-soak-60m-<transport>-<sha>-<run>-<attempt>` 中 `release-60m-<transport>.json` 的提交、尝试编号、目标时长、实测时长、终态和退出码。还要检查滚动重启、恢复和资源归零。各检查点的 `RetainedBytes` 应等于同一轮完整阻塞 GC 的堆大小减去碎片字节。并发分配期间的 `TotalMemoryEstimateBytes` 只保留作排错。用 [内存校验脚本](../eng/check_chaos_memory.py) 对照首尾样本和增长率。
   - 并行的 `generated-abi-dynamic-module-soak-<run>-<attempt>` 至少持续 3,600 秒，每轮完整执行 10 个独立进程。使用 [轮换校验脚本](../eng/check_abi_churn.py) 从 `tests.json`、`test.log` 及 `summary.txt` 逐一复核用例、退出结果、执行顺序、单调时钟与工作量。历史记录缺少逐进程时钟，本地记录缺少运行编号，两者均不得用于晋升。
   - Nightly 还会启动常规性能烟测和分配趋势，单独报告，另行记录针对性对照。[Release Gate](../.github/workflows/release-gate.yml) 的 120 秒 SharedMemory 烟测也不能抵销这两项长稳。

   两个开关默认均关闭。只打开 `release_soak` 时仍为 10 分钟（ABI 600 秒），不替代 正式长稳；只打开 `release_soak_1h` 不生效，仍与日常定时任务一样运行两小时常规长稳。发布前等待三项全部通过；非注入错误、崩溃、恢复超时或资源泄漏须先处理。2.0.0 的异步验收例外不沿用。
   5.0 晋升前必须在受保护的 `main` 上为同一次 Nightly 运行同时选择 `release_soak`、`release_soak_1h` 和 `release_node_soak_1h`。这项验证使用带 `sharplink-release-soak` 标签的专用 Linux 运行器，执行单进程的插件换代、断连、回调、取消订阅和双工校验。每轮换代记录托管堆、RSS、线程和句柄。等待双端会话的 `Completion`，要求 `completedSessions == 2 * cycles`，并核对双方物理会话登记表清空、租约归零、插件程序集回收。跳过作业、缺少报告或累计业务窗口不足 3,600 秒都会阻断晋升。PR 的 10 秒演练和分段执行均不计入连续长稳。

   对照 `checkpoints.jsonl` 和 `final.json` 核验单进程时长。每轮业务起止点 `workStartTicks` 与 `workEndTicks` 使用同一单调时钟，单位为 100 纳秒。业务窗口至少 60 秒，相邻空闲检查点间隔最多 105 秒。按轮累加窗口得到 `workSeconds`。轮换、建连、回调排空、断连和回收等开销计入 `overheadSeconds`，两者合计为 `seconds`。最后一次检查点至轮换计时结束至多 45 秒，随后停止双端。复核启动前、首次空闲、空闲检查点峰值与停止后的进程资源差值，并检查 `lastUnreleased`。旧版只有总时长的归档须保留为历史记录，重新执行才能取得新版凭据。
7. 5.0 性能比较唯一基线为 3.x 最后一个正式版 `v3.3.0`（`a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867`）。按[同机基准步骤](../eng/perf/v5/README.md)交错运行至少五轮，4.x 数据不进入性能采样、门禁或报告。分别记录该基线和候选版本的分配矩阵、六项分配预算、千连接空闲占用与针对性性能对照。保留提交、机器、运行时、原始报告与复测原因，覆盖基础传输、重试、准入、流式、真实载荷与并发延迟。分别报告产品分配与进程总分配、托管驻留量与 RSS、物理核数与并发度。完整 JIT 与 NativeAOT 性能矩阵独立运行。
8. 执行传递依赖漏洞和弃用扫描；高危漏洞或运行时可达的中危漏洞必须在发布前解决。

### 独立的完整性能矩阵

[功能组合 smoke](../eng/perf/README.md#功能组合首批可执行-smoke) 与下面的正式性能矩阵、分配门独立；不能作为冻结候选的完整组合验收。

实际执行入口是 [`eng/run-performance-matrix.sh`](../eng/run-performance-matrix.sh)。其默认 tier 为 `smoke`、默认 runtime 为 `jit`，不能省略配置后把结果称为完整 JIT/NativeAOT 矩阵。完整候选在支持的平台使用：

```bash
performance_root="$PWD/artifacts/performance/4.1/$(git rev-parse HEAD)"
mkdir -p "$performance_root"
performance_attempt="$(mktemp -d "$performance_root/attempt.XXXXXX")"
SHARPLINK_MATRIX_TIER=full \
SHARPLINK_MATRIX_RUNTIMES=jit,aot \
SHARPLINK_MATRIX_REPETITIONS=5 \
SHARPLINK_MATRIX_OUTPUT="$performance_attempt" \
bash eng/run-performance-matrix.sh
```

每次尝试均创建新的 attempt 目录，分片也使用各自独立的新目录。脚本会删除同名旧报告并复用 AOT 输出，不能通过复用旧路径补跑来覆盖先前失败或样本。

`full` 当前包含五种传输（Windows 默认排除 UDS）、三种 profile、六种 Unary payload、五轮重复及 pool 1/1、1/4（AnonymousPipe 仅 1/1）。默认并发为 1/8/32/128/256/512，64 KiB payload 降至 1/8/32/128、1 MiB 降至 1/8/32；固定队列 OneWay 为 c1，多生产者背压单列且仅在 JIT 执行。另有 yield/delay 和 `streams --operation all --stream-size 256`。预热 5 秒、测量 20 秒；以脚本的实际参数和报告内容为准，报告文件数不等于测试 cell 数。

可按传输、profile、runtime、workload 分片执行，但须在运行前记录完整预期覆盖表，保留每个分片的配置和失败结果，并核对合并后的缺失、重复、跳过及平台限制。降低重复数、缩小 payload/并发或只运行 smoke 不能作为完整矩阵交付。[Performance Matrix Smoke 工作流](../.github/workflows/performance-evidence.yml) 是正确性导向的短验证，不是正式完整性能验收。

每份证据绑定干净 source SHA、实际 DLL/NativeAOT 可执行文件哈希、SDK/runtime、OS/架构/CPU及全部 workload 参数。版本对照应预先固定 baseline/candidate 和判据，在相同机器、配置与负载下交替执行，保留全部样本；环境或工具版本不匹配的实验不得重标成发布证据。现有 allocation、采样准确性与扰动门槛独立保留，不因完整矩阵运行成功而视作已通过；统计上未发现显著差异也不等于已证明等价。

OneWay 矩阵测量本地发送队列在背压约束下接受请求的速率。报告接收端吞吐时，另行记录业务完成次数，并确认同一连接已排空。#732 方法事实、#775 冷维护等改动仍需各自的生命周期、生成代码尺寸和匹配的性能证据。下述 2.0.3 例外仅适用于该版本。

### 仅限 2.0.3 的性能验收例外

2026-10-04，发布负责人在了解原采样干扰门禁失败及尚未证实的根因后，明确接受本次有限性能验收并要求继续发布工作。此例外只适用于 `2.0.3`，不改变后续版本的默认完整矩阵或采样器原分析器。

- 在最终干净 `main` 的精确提交重建并核对实际 DLL 身份，执行原 micro 1M × 5 的全部 100 点、原 42 进程交替干扰对照和 Dual 准确性检查。原分析器、原阈值与所有失败值完整保留；仅 P99.9 的绝对 ±3% 失败作为本次接受并披露的性能局限，不再单独阻止发布。吞吐/P99 的绝对 ±3%、分配 ≤0.001 B/record、零错误、准确性、样本完整和排空仍是硬条件。
- 执行 36 个单轮正式采样探针：TCP/SharedMemory × Balanced/LowLatency/Throughput × Add/Echo32B/OneWay × c128/c512，池 1/1、发送队列 64 MiB、5 秒预热、10 秒测量、容量 300M；保留正常 OneWay 有界重试语义。零错误、完整样本、资源排空、精确提交及无超时必须通过，不把单轮结果称为完整五轮基线。
- 有限性能部分预计约 20–25 分钟，总预算 30 分钟；超时无效，不自动重试。省略 UDS/NamedPipe/AnonymousPipe、池 1/4、更大 payload、完整矩阵五轮、Async/Stream 性能、原始背压专项及宽 recorder 的 metrics/tracing/static/dynamic 性能代表，明确记录完整矩阵未完成。
- 此前 `966041a9` 的 c128 P99.9 从 62.097 增至 67.918 µs（+9.374%，绝对 +5.821 µs），c512 为 −11.908%；这些是同一候选开启/关闭采样的对照，不是 2.0.3/2.0.2 的版本对照。轮间波动显著，但没有证明差异全部来自噪声或已查明 GC/调度根因；不能将此例外写成原门禁已通过。最终提交须保存自身完整结果，不拼接旧提交证据。
- 其他要求全部保留：完整正确性、安全扫描、12 个库包/符号/版本/依赖/提交身份、空缓存安装、AOT、三平台 Release Gate、约 10 分钟 soak/ABI、分支保护及发布环境。全部硬条件正常通过后才创建标签/Release 和发布 NuGet。有限性能预算不是整个发布流程的总耗时。

## GitHub 门禁

日常功能通过 PR 合并到 `dev`。正式候选以 `dev → main` Release PR 收口；该 PR 自动运行三平台 Release Gate、NativeAOT、包安装和 Chaos。合并后若 SHA 变化，必须在最终 `main` 提交手工重跑 Release Gate，构建、包和性能证据不能沿用不同 SHA 的 PR head 结果。

创建标签前确认：

- `main` 上准备打标签的目标提交与本地冻结提交一致，并且完整 SHA 已通过 Release Gate；
- 分支保护要求评审和所有必需检查；
- GitHub 私有漏洞报告已启用；
- NuGet.org Trusted Publishing 已为仓库、`release-gate.yml` workflow 和 `release` 发布环境配置；
- Release notes 与 `CHANGELOG.md` 一致，预发布标记正确。

标签采用 `v<package-version>`。标签和 GitHub Release 必须在所有必需门禁通过后创建（2.0.0 的 5 小时异步长稳按上述明确例外处理），不使用标签来试跑尚未确认的候选代码。

## 首次 Trusted Publishing 配置

这一步由仓库和 NuGet.org 管理员在首次发布前完成一次，不能由本地提交代替：

1. 在 GitHub 仓库 `Settings → Environments` 创建 `release` Environment；建议配置 Required reviewers，并添加环境 secret `NUGET_USER`，值为 NuGet.org profile username（不是邮箱，也不是 API key）。
2. 在 [NuGet.org Trusted Publishing](https://www.nuget.org/account/trustedpublishing) 创建 policy：Repository Owner=`SunSi12138`、Repository=`SharpLink`、Workflow File=`release-gate.yml`、Environment=`release`。Policy 的个人或组织所有权必须与所有待发布 SharpLink 包的实际 NuGet.org owner 一致。
3. 启用 GitHub Private vulnerability reporting、Dependabot alerts 与 dependency graph；首次合并 CodeQL workflow 后确认 Security 页面产生 C# 分析结果。把 `release-gate.yml` 设为标签发布前的必需检查。私有仓库的新 policy 需在其临时有效期内完成第一次成功发布。
4. 在首次正式标签前先用本地 `dotnet pack Sharplink.slnx -c Release -o artifacts/nuget` 和 `./eng/verify-packages.sh artifacts/nuget` 检查包；只有 policy 与 Environment 都就绪后才推送发布标签。

## 发布与回滚

在仓库设置中保留 `release` 环境的独立审批人，限制部署只来自受保护的 `main`。NuGet 的受信任发布策略仍绑定原工作流文件和环境。GitHub 的分支保护、环境审批和策略配置须由管理员逐项复核。

1. **核验与冻结**。PR、标签推送和手动默认的 `verify` 都不请求发布凭据。正式标签的验证运行把同一次 `pack` 的库、符号、CLI 和原始散列清单保存为 `frozen-<run>-<attempt>`，将 `batch.json` 的 SHA-256 写入运行摘要。记录该摘要及验证运行 ID，等待所有必需作业通过。
2. **无写入演练**。在同一提交的受保护 `main` 上手动启动 [Release Gate](../.github/workflows/release-gate.yml)，选择 `rehearse`，填写稳定版本 `version`、标签验证运行 `validation_run`、同时包含三项一小时证据和单进程 1 小时证据的 `soak_run`、与 v3.3.0 的 `full` 对照 `performance_run` 以及 `manifest_sha256`。演练只读取已有工件、NuGet 包和符号文件。检查 `matrix.json`、`paired-review.json` 和 `audit.json`。缺少必需格、Skipped、Failed 或重复格均阻止晋升。平台例外单列 Unsupported，并记录原因。
3. **审批与晋升**。新建一次运行并选择 `promote`，逐项复用演练的输入。只有存在未发布的库、符号包或工具才会进入 `release` 环境审批。审批后重新检查主分支、标签、提交、包 ID、稳定版本、库及符号的 SHA-256 和工具摘要。晋升过程不重建包。先依照 `eng/package_inventory.py` 的依赖顺序发布缺失的库及匹配符号，再发布 CLI。发布后的 `confirm.json` 分别记录 NuGet 签名包的 `signedSha256` 和符号包的 `symbolSha256`。另用空缓存核查符号服务和工具安装。
4. **中断恢复**。等待 NuGet 索引更新后重新发起 `rehearse`，确认相同 ID 和版本的已签名包通过 `dotnet nuget verify --all`，并且除签名项外每个文件均与冻结包一致。独立读取 NuGet CDN 上的 `.snupkg`，按原始字节核对冻结清单的 SHA-256。冲突、身份不明和索引访问错误一律阻断。使用相同输入新建 `promote` 并重新审批，仅上传仍缺失的包。旧工作流的重跑不用于推送。若库已发布而符号包缺失，确认会失败。复核符号服务状态后，重新审批的运行可单独补传缺失的符号包。

用 `python3 -B -m unittest eng.tests.test_release_promotion` 离线检查错误版本、错误提交、缺包、重复运行和部分完成等路径。

NuGet 包不可覆盖或删除来替代修复。若发布内容有缺陷：

1. 立即停止继续推广并记录影响范围；
2. 对错误版本执行 deprecate（需要时给出替代版本）；
3. 从已发布提交创建最小修复，重复完整门禁并发布新的补丁版本；
4. 安全事件按 `SECURITY.md` 协调披露。

## RC 后允许延后

下列项目提升维护成熟度，但不改变当前二进制正确性，可以在不阻塞 RC 的前提下继续完善：持续 fuzzing、OpenSSF Scorecard、包签名/构建证明、跨机器长期性能实验，以及更多社区模板本地化。它们不能替代上述正确性、安全、包安装、Chaos 和性能门禁。
