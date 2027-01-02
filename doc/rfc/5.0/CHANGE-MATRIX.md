# RFC-512　配置写入屏障验收矩阵

按 [RFC-512「验收」](./RFC-512-control-plane.md#验收) 和 [5.0 Server 公开接口](../../../eng/public-api/5.0.0/SharpLink.Server.api.txt) 逐项核对。Linux 的首批逐例复核见下文。签收仍需按最终候选提交单独核对，参见[验收证据索引](./TEST-EVIDENCE.md)。

## 读表和复测

把待测写入记作 A。各阶段按方法编号和事件参数分别核对 **停止、第二写者 B、取消 A 的令牌**，每次只选一种事件。所有 `DisposeAsync` 行均只有停止和第二写者，入口无取消令牌。C5 只补充停止和取消两类事件。例如目标刷新在交换前查 T11 的 `refreshStamp` 和 `refreshImplicit`，选 `prepared`，分别核 `stop/writer/cancel` 及直接和 Try 两条路径。末列补充断言的范围以方法索引为准，不能据此推及整行。

| 阶段 | 事件位置 | 必核结果 |
| --- | --- | --- |
| 准备前 | 保存条件后、A 进入前。B 先提交，A 仍用旧条件 | 已停机不接受新发布。重复撤回与旧条件冲突分开。预取消核原令牌。完整旧条件不得触发清单读取、拦截器枚举或解析器。 |
| 交换前 | A 已进入，尚未交换。暂停准备、外部回调或取锁 | 停止或取消胜出时拒绝发布，候选及迟退任务均有归属。B 胜出则已取修订的 A 不得重取修订覆盖 B。检查旧路由、资产、拨号和实际释放。 |
| 交换后 | A 已发布，优先停在交付句柄或回执前。B 仍带 A 开始时的条件 | A 必须交付原结果。核对发布者、所有者、修订、目录及可查的原回执。同修订的 B 不得再提交。停止引起的后续撤回另计，取消不得回滚。 |
| 排空中 | 已取得 A 的结果，显式保持旧调用、流、连接或清理任务未退出 | 分别注入事件，复核回执、旧租约和最终释放次数。另用独立令牌取消 `WaitAsync`、`DrainAsync` 的观察，核对仍可继续等待。 |

**时点和限制**

- **锁前** 使用 [AtNodeChangeGate](../../../test/SharpLink.IntegrationTests/NodeV5ChangeBarrier.cs)。测试持有节点锁，待专用线程进入委托并处于 `WaitSleepJoin` 时注入事件。定位依赖当前实现的首个阻塞点，线程状态不能标识具体锁。未在锁内检查与交换之间插入事件。
- **读前** 仅在同步入口已返回 `ValueTask`、调用方尚未读取结果时注入。**挂起** 表示提交后确有未完成的交付步骤，见各方法指定的定时器、传输或引用归还屏障。**待释放** 表示撤回已生效，释放入口返回的任务还在等待清理。不能把三种时点互换。
- **即** 表示本次提交没有置换待排空的资源。事件改在取得结果后立即注入，核零剩余、已释放和回执稳定。目标创建只有句柄，核原句柄及所有权。**～** 表示部分覆盖，如没有注册修订或退役回执的相邻操作。内部提交、未固定先后的并发写和带新条件的后续写也只能作补充。
- 同修订指相同的 `PublisherEpoch`、`RegistrationId` 和 `Revision`。创建无前置修订，改用同契约或同名目标争夺首次所有权，重复者应为 `AlreadyExists`。仅数字条件默认来自接收者。省略条件时，B 在 A 进入前提交只检验后续写或重复撤回。同修订竞争须在 A 取修订后安排 B。S14 和 T11 的省略条件分支让 B 在入口前先撤回。B 先替换、A 在同一存活所有者上接续提交的测试见 S17、T15。异域、跨代次、解析源修订、定时器到期或取消观察均另计。
- 除另注外，每行同时查直接入口和同名 `Try…Async`。对照 [RpcChangeExtensions](../../../src/SharpLink.Server/Node/RpcChangeExtensions.cs) 的 `expectedChange`、实例方法的 `expectedRevision` 和省略条件。创建没有条件参数，目标刷新没有数字条件。预期拒绝分别核 `RpcChangeException.Code` 与 `ChangeResult.Code`，参数错误、调用方取消及解析器异常另验。

## 服务与灰度

| 写域与入口 | 准备前 | 交换前 | 交换后 | 排空中 | 补充断言 |
| --- | --- | --- | --- | --- | --- |
| 单服务创建 · `SharpLinkNode.CreateServiceAsync<T>(实例)` | S13 | S13 | 读前 S13 | 即 S13 | S1、S2 |
| 单服务创建 · `CreateServiceAsync<T>(工厂, 生命周期)` | S13 | S13 | 读前 S13 | 即 S13 | — |
| 整组创建 · `CreateServiceAsync(Assembly)` | G6 | G6 | 读前 G6 | 即 G6 | G1–G3 |
| 单服务替换 · `RpcService<T>.ReplaceServiceAsync(实例)` | S14、S17 | S14 | 读前 S15 | S15 | S2–S7 |
| 单服务替换 · `ReplaceServiceAsync(工厂, 生命周期)` | S14、S17 | S14 | 读前 S15 | S15 | S5、S8 |
| 组内局部替换 · `RpcServiceGroup.ReplaceServiceAsync<T>(实例)` | G7 | G7 | 读前 G8 | G8 | G4 |
| 整组替换 · `ReplaceServiceAsync(Assembly)` | G7 | G7 | 读前 G8 | G8 | G3、G5 |
| 单服务撤回 · `RpcRegistration.RemoveServiceAsync` | S14、S17 | 锁前 S14 | 读前 S15 | S15 | S2、S3、S5、S9–S11 |
| 整组撤回 · `RpcRegistration.RemoveServiceAsync` | G9 | 锁前 G9 | 读前 G9 | G9 | G4 |
| 暂存 · `RpcService<T>.StageServiceAsync(实例)` | R3 | R3 | 读前 R3 | 即 R3 | S2、R1 |
| 暂存 · `StageServiceAsync(工厂, 生命周期)` | R4 | R4 | 读前 R4 | 即 R4 | R1 |
| 暂存 · `RpcServiceGroup.StageServiceAsync(Assembly)` | R5 | R5 | 读前 R5 | 即 R5 | — |
| 权重 · `RpcRollout.SetWeightAsync` | R6、R14 | 锁前 R6、R14 | 读前 R6、R14 | 即 R6、R14 | R1 |
| 健康 · `RpcRollout.UpdateHealthAsync` | R7、R15 | 锁前 R7、R15 | 读前 R7、R15 | 即 R7、R15 | R1 |
| 晋升 · `RpcRollout.PromoteAsync` | R8 | 锁前 R8 | 读前 R8 | R8 | R1 |
| 丢弃 · `RpcRollout.DiscardAsync` | R9 | 锁前 R9 | 读前 R9 | R9 | R1 |
| 协调晋升 · `PeerSession.PromoteTogetherAsync` | R10 | R11 | 挂起 R12 | R13 | R2 |

[NodeRegistry](../../../src/SharpLink.Server/Node/NodeRegistry.cs) 的 `Change` 同步准备并提交，`Stage` 返回候选句柄。创建和暂存均通过 `Commit` 传入空退役集合，可从服务所有者取 `LastChange`。工厂在激活时调用，阻塞业务工厂不能定位发布前屏障。整组与局部更新共享组修订。暂存另核兼容性检查后重验修订。

[RpcService](../../../src/SharpLink.Server/Node/RpcService.cs) 的撤回、改权、晋升、丢弃及 [UpdateHealth](../../../src/SharpLink.Server/Node/NodeRolloutHealth.cs) 的检查和交换均为同步。改权和健康更新保留两代，退役集合为空。晋升使原主代退役，丢弃使候选退役，撤回应同时处理主代和暂存候选。灰度操作须区分单服务和服务组。协调晋升另捕获灰度修订并返回 `RpcPromotionResult`，没有 Try 或显式条件重载。

## 目标与节点策略

| 写域与入口 | 准备前 | 交换前 | 交换后 | 排空中 | 补充断言 |
| --- | --- | --- | --- | --- | --- |
| 创建 · `SharpLinkNode.CreateTargetAsync` | T10 | T10 | 读前 T10 | 即 T10 | T1、T2 |
| 替换 · `RpcTarget.ReplaceAsync` | T11、T15 | T11 | 挂起 T12 | T12、T14 | T1–T7 |
| 刷新 · `RpcTarget.RefreshAsync` | T11、T15 | T11 | 挂起 T12 | T12、T14 | T2、T4、T6、T8 |
| 撤回 · `RpcTarget.RemoveAsync` | T11、T15 | 锁前 T11 | 读前 T12 | T12、T14 | T1、T2、T4、T9 |
| 准入 · `SharpLinkNode.UpdateAdmissionAsync` | P5 | 锁前 P4、P6 | 读前 P4、P6 | 即 P5 | P1、P2 |
| 请求压缩 · `UpdateCompressionAsync(responses: false)` | P5 | 锁前 P4、P7 | 读前 P4、P7 | 即 P5 | P1–P3 |
| 响应压缩 · `UpdateCompressionAsync(responses: true)` | P5 | 锁前 P4、P7 | 读前 P4、P7 | 即 P5 | P1–P3 |
| 入站链 · `ReplaceInterceptorsAsync(outbound: false)` | I4 | I4 | 读前 I4 | I4 | I1、P3 |
| 出站链 · `ReplaceInterceptorsAsync(outbound: true)` | I5 | I5 | 读前 I5 | I5 | I2、I3 |

[NodeTargets](../../../src/SharpLink.Server/Node/NodeTargets.cs) 的 `CreateTargetAsync` 同步复制配置并发布初始句柄，修订为 1，没有旧池和创建回执。核对同名查询的对象身份及停止后原句柄上的独立撤回。创建在复制后检查取消，T2、T10 均不能证明预取消没有枚举。替换、刷新经 `ChangeAsync` 准备，`PublishTarget` 同步交换或撤回。即使池为空，也须核对尚未返回的解析、预热和物理清理任务。T6 的后续撤回使用新条件，T12 的第二写者用原条件。

[UpdateAdmissionAsync](../../../src/SharpLink.Server/Node/NodeAdmission.cs) 和 [UpdateCompressionAsync](../../../src/SharpLink.Server/Node/PeerCompression.cs) 同步验证并在节点锁内复核修订，使用 `new Retirement([])`，无旧租约交给回执。前者不清零在途计数，后者两个方向共享修订。[ReplaceInterceptorsAsync](../../../src/SharpLink.Server/Node/NodeInterceptors.cs) 也同步返回，但在锁外枚举，旧链可被调用或流保留，排空列必须单测。入出站共享修订，只有被替换方向的原链退役。

## 释放入口与相邻写操作

| 入口 | 准备前 | 交换前 | 交换后 | 排空中 | 补充断言 |
| --- | --- | --- | --- | --- | --- |
| `RpcRegistration.DisposeAsync` · 单服务 | S16 | 锁前 S16 | 待释放 S16 | S16 | S10、S12 |
| `RpcRegistration.DisposeAsync` · 整组 | G10 | 锁前 G10 | 待释放 G10 | G10 | G4 |
| `RpcTarget.DisposeAsync` | T13 | 锁前 T13 | 待释放 T13 | T13 | T9 |
| `SharpLinkNode.ImportModuleAsync` | ～M2 | ～M2 | 挂起 ～M2 | ～M4 | M1 |
| `RpcModule.DisposeAsync` | ～M3 | 锁前 ～M3 | 挂起 ～M3 | ～M4 | M1 |
| `PeerSession.SetResponseCompressionAsync` | ～C3 | ～C3、～C5 | 挂起 ～C4、～C5 | ～C4 | C1、C2 |

- 服务和目标的释放入口没有显式条件或 Try。它们以空修订撤回并等待已有或新建的 `WhenReleased`。服务释放使用异步等待，不能要求包装任务与底层任务引用相同。节点 [BeginStop](../../../src/SharpLink.Server/Node/SharpLinkNode.cs) 会撤回目标和服务。停止后旧条件可冲突，使用撤回后的当前条件可取回既有回执。
- [模块导入](../../../src/SharpLink.Server/Node/NodeModules.cs) 按 [RFC-504](./RFC-504-module-catalog.md) 观察独立资产引用。允许同一图有多名持有者，释放仅归还本引用。导入与释放均无 Try、注册修订或退役回执，不能要求同图写者仅一人成功。排空列观察撤回旧图后仍在使用它的动态代理调用。
- [会话响应偏好](./RFC-529-compression.md) 由本地签发递增序号，返回对端确认的有效序号，无 Try、调用方指定修订、变更历史或退役回执。公开写者可获新号，用内部 `QueryAsync(6,…)` 发送同号异值才构成同号冲突。交换前后主要以本地发送前、读取确认后定位，C5 另观察请求和应答在途。发送端不可直接暂停对端锁内的 `ApplyPreference`。仅凭本地取消无法判断远端是否生效。排空列保留旧下载，另核编码与容量。会话关闭、释放绑定和调用准备不计作策略发布。

## 方法与断言索引

以下新增方法位于 [SharpLink.IntegrationTests](../../../test/SharpLink.IntegrationTests/) 的 `NodeV5Tests`。表内组数按源码参数静态展开，合计 **2,227 组**，其中组写入按未标注的布尔参数展开两值，策略不含 P1、P2 原有的 6 组。编号在多格出现时按方法与参数去重。S17、R14、R15、P6 和 P7 共 120 组在 `3a2157ef` 已有源码，随后补录到索引。

- `useTry/viaTry/tryWrite` 取 `false/true` 分别对应直接及 Try。`stamp/number/implicit` 依次为完整、数字和省略条件，G7–G9 用 `omitted` 表示省略，可空数字参数传 `null`。A 省略条件时，提交后到来的同修订 B 仍须显式使用旧条件。
- `race/interruption/interference` 取 `stop/writer/cancel`，策略把写者记作 `compete`，拦截器分 `same/opposite`，会话另有 `replay`。阶段通常依次为 `before/prepared/published/draining`，G6–G10 用 `committed` 表示交换后，G8–G10 和 T12、T13 用 `drain` 表示排空中。即时核对用 `immediate`，其他取值见下表。
- [共享屏障](../../../test/SharpLink.IntegrationTests/NodeV5ChangeBarrier.cs) 中 `ChangeWrite` 分开读取两种公开结果。`CancelChangeObserversAsync` 分两次取消观察，核原令牌且第一个取消不得中断第二个等待。实际清理、再次等待与释放次数按各方法另核。

### 单服务和服务组

| 编号 | 方法与参数 | 组数 | 屏障和断言 |
| --- | --- | ---: | --- |
| S13 | [`SingleServiceCreationKeepsOneOwner`](../../../test/SharpLink.IntegrationTests/NodeV5SingleChangeTests.cs)，`source=instance/factory` | 48 | 暂停生成存根的构造回调，核临时持有、未发布目录及停止后准备者仍在。创建失败分辨 InvalidState、AlreadyExists 和原令牌。提交后核句柄、修订 1、空退役集合、停机另行撤回以及借入和工厂所有权。 |
| S14 | [`SingleServiceChangeRechecksBeforeCommit`](../../../test/SharpLink.IntegrationTests/NodeV5SingleChangeTests.cs)，`operation=instance/factory/remove` | 108 | 替换停在存根回调，撤回停在取锁前。核旧完整条件和预取消不读清单、旧调用仍持有原实例、赢家回执、新路由及释放。A 省略条件且 B 在入口前先撤回时，A 重复撤回复用原回执，替换报 Conflict。 |
| S15 | [`SingleServiceChangeKeepsTheCommittedReceipt`](../../../test/SharpLink.IntegrationTests/NodeV5SingleChangeDrainTests.cs)，同 S14 | 108 | 旧条件 B 报 Conflict。停止另行撤回已替换的服务，已撤回则复用回执。保留主代流租约，撤回另持候选调用。核原回执、两类观察取消、剩余数和每代释放。 |
| S16 | [`SingleServiceDisposalJoinsOneWithdrawal`](../../../test/SharpLink.IntegrationTests/NodeV5SingleChangeDrainTests.cs) | 8 | `prepared` 在取锁前，`draining` 在候选调用归还后。显式撤回先行则共享回执，迟到的旧条件冲突。两次释放均等主代流归还，零调用后仍等锁外异步清理。 |
| S17 | [`ImplicitServiceWriteFollowsReplacementOnTheSameOwner`](../../../test/SharpLink.IntegrationTests/NodeV5SelectionChangeSingleTests.cs)，`operation=instance/factory/remove`，`useTry=false/true` | 6 | 补 S14 的 `before/writer/implicit`。B 用完整条件工厂替换至修订 2，A 进入时未指定条件，以同一存活所有者接续替换或撤回至修订 3。新准入查实例或 RouteRetired。分别持有两笔被置换调用，先释放修订 3 对应旧代，核修订 2 的退役仍等待原始调用。复查历史、所有权和释放次数。 |
| G6 | [`GroupCreationKeepsOneOwnerAcrossPublication`](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeTests.cs) | 24 | 最后一个存根暂停时首个成员已持有资产，目录仍空。核重复创建拒绝、原句柄、修订 1 的空退役集合和停机撤回的修订 2。 |
| G7 | [`GroupReplacementChecksTheOriginalRevisionBeforeExchange`](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeTests.cs)，`single=true/false` 对应局部、整组 | 72 | B 采用另一种替换。完整旧条件不读清单。B 在 A 入口前先提交时，省略条件的 A 可顺序提交至修订 3。存根暂停期间 B 胜出时三种条件均拒绝 A。停止时节点释放等待准备者。 |
| G8 | [`GroupReplacementKeepsItsReceiptAndStreamUntilRelease`](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeTests.cs)，同 G7 | 72 | 核影响契约、兄弟代次、历史和新调用实例。取消两类观察后旧流仍可读完。节点只释放自有单例，借入实例由调用方释放。 |
| G9 | [`GroupWithdrawalKeepsOneReceiptForPrimaryAndCandidate`](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeWithdrawalTests.cs) | 72 | 主代与候选各持流租约。`gate` 在取锁前，`drain` 在主代实际释放后、候选归还前。核旧条件冲突、重复撤回取得原回执，早期取消后原条件仍可用。 |
| G10 | [`GroupDisposalJoinsTheSamePhysicalWithdrawal`](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeWithdrawalTests.cs) | 8 | 同 G9 的时点。停止或显式撤回先行时复用撤回。重复释放、撤回清理和停机后的节点释放都要等待候选流。 |

[单服务夹具](../../../test/SharpLink.IntegrationTests/NodeV5SingleChangeFixture.cs)和[组夹具](../../../test/SharpLink.IntegrationTests/NodeV5GroupChangeFixture.cs)使用节点私有清单和生成存根，工厂取 `Singleton`。目录断言读取节点内部状态。S15、S16 保留网关租约，未枚举业务流。G8–G10 取得指定代次的原生流租约并在实例上直接枚举。这些用例不涉及远端传输，跨程序集及依赖另查 G1–G5。

### 本地灰度和协调晋升

| 编号 | 方法与参数 | 组数 | 屏障和断言 |
| --- | --- | ---: | --- |
| R3、R4、R5 | [`StageServiceAtPublicationBarrier`](../../../test/SharpLink.IntegrationTests/NodeV5RolloutChangeTests.cs)，依次为 `source=instance/factory/assembly` | 216 | `comparing` 在 `Preserves` 读取 `RpcAssemblyHash` 时单次重入。主代快照和全部候选资产已保留，本线程未持节点锁。B 另暂存。核每个契约的代次、句柄、零权重、空退役集合、延迟激活及资产归零。 |
| R6、R7 | [`RolloutPolicyAtPublicationBarrier`](../../../test/SharpLink.IntegrationTests/NodeV5RolloutChangeTests.cs)，依次为 `operation=weight/health` | 288 | `gate` 在取锁前。B 改权至 23。核 A 的权重 70 或健康策略、候选仍有效时新采样的健康读数、两代保留和空退役集合。 |
| R8、R9 | [`FinishRolloutAtPublicationBarrier`](../../../test/SharpLink.IntegrationTests/NodeV5RolloutChangeTests.cs)，依次为 `operation=promote/discard` | 288 | `gate` 同 R6，B 仍改权。两代各持一次调用，回执只保留被置换的一次。旧句柄冻结，节点仍运行时旧代拒绝新准入。核取消观察、归还租约后再次等待、每代释放与存活代独立撤回。 |
| R10 | [`CoordinatedPromotionAtPublicationBarrier`](../../../test/SharpLink.IntegrationTests/NodeV5CoordinationChangeTests.cs)，`before` | 12 | 停止后拒绝会话，预取消核原令牌。B 用原完整条件先丢弃候选，A 持原句柄报 Conflict。均未触发对端审批。 |
| R11 | 同 R10，`approval` | 12 | 对端审批已收到固定修订的提议，尚未返回。停止或取消须在放行审批前结束。B 以同修订改权后放行，A 报 Conflict。两端均未晋升，发起端无待恢复记录。 |
| R12 | 同 R10，`published` | 12 | 本地已晋升，控制子操作 11 尚未发到对端，核发起端保存的双端恢复信息。停止或取消须在传输挂起时交付原回执、`PeerReady=false` 和 Unavailable。停止另撤回并清除记录，取消保留记录。旧条件丢弃被拒后放行，核两端确认及新路由。 |
| R13 | 同 R10，`draining` | 12 | 双端确认且结果已交付，两端各持有新旧两代调用。再停止发起端、用原条件丢弃或取消调用方令牌。核两端回执、观察取消、租约归还和两代各释放一次。 |
| R14 | [`RolloutPolicyControlsDefaultAdmissionAtPublication`](../../../test/SharpLink.IntegrationTests/NodeV5SelectionChangeTests.cs)，`operation=weight` | 48 | 补 R6 全部四个阶段。候选从 100% 调为 0%，原暂停窗口仍在，两会话与兄弟契约均回到主代。B 用同一完整条件更新健康策略。 |
| R15 | 同 R14，`operation=health` | 48 | 补 R7 全部四个阶段。重设后已暂停的绑定重回候选，新窗口一成一败后在 50% 阈值再次暂停。另一会话与同组另一契约仍选候选，健康计数独立。B 用同一完整条件改权至 0%。 |

[本地屏障](../../../test/SharpLink.IntegrationTests/NodeV5RolloutChangeBarrier.cs)中 B 用原完整条件。B 在 A 入口前提交时，省略条件的暂存报 RolloutInProgress，已有候选的后续操作可顺序提交。R6–R13 的 `group=false/true` 分别取单服务和双契约组。[灰度夹具](../../../test/SharpLink.IntegrationTests/NodeV5RolloutChangeFixture.cs)只激活 Counter，通过指定代次取得原生调用租约。目录查本地 `DiscoverGateway`，不验证默认权重分流、远端目录通知或跨加载上下文升级。[协调夹具](../../../test/SharpLink.IntegrationTests/NodeV5CoordinationChangeFixture.cs)用 `reverse=false/true` 切换发起方向，干预施于发起端。对端参与审批和恢复，不能由此推断跨节点原子提交。

R14、R15 每项均为 `group=false/true` × `phase=before/gate/published/immediate` × `interruption=stop/writer/cancel` × `tryWrite=false/true`。A、B 固定使用修订 4 的完整条件，数字和省略条件仍见 R6、R7。取锁前用共享的 AtNodeChangeGate。发布后在同步 ValueTask 读前或读后注入事件，两项策略均即时退役。停止会关闭准入，已提交时先核默认选路再停，停后新准入核 Unavailable。早期取消保留原路由，早期 B 胜出核跨策略路由，后期取消或旧条件 B 不得改写原回执及生效路由。停止撤回和主动清理均另计修订，双代调用归还后检查最终释放。

[选路夹具](../../../test/SharpLink.IntegrationTests/NodeV5SelectionChangeFixture.cs) 显式代次的 HoldRolloutCall 只用于标定实例和保留两代租约。另用 `AcquireAsync(generation: null)` 走原生准入并激活，实际调用 Counter.Add 和同组 IJsonFlow.First，按实例、返回值和流租约所在代次核对。用调用结果手动完成健康采样。未经过对端传输、会话缓存或目录通知。权重仅取确定性的 0% / 100%，不估计中间概率分布。

### 目标、准入、压缩与拦截器

| 编号 | 方法与参数 | 组数 | 屏障和断言 |
| --- | --- | ---: | --- |
| T10 | [`TargetCreationKeepsTheNameAndItsOriginalHandle`](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeBarrierTests.cs) | 24 | `copy` 暂停锁外端点枚举。核同名占用、停机拒绝或原取消令牌。发布后按名称取回同一对象，核初始修订 1 和独立撤回修订 2。 |
| T11 | [`TargetWritersDiscardSupersededSnapshotsBeforePublication`](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeBarrierTests.cs) | 96 | `prepared` 在替换或刷新复制端点时暂停，撤回在取锁前。核复制及解析次数、原快照、源修订、赢家回执。准备前省略条件且 B 先撤回并同名重建时，原句柄不能改写新所有者，重复撤回复用旧回执。 |
| T12 | [`TargetPublicationRetainsItsReceiptAndPendingResolver`](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeDrainTests.cs) | 96 | `published` 在替换或刷新交换后暂停期限定时器的释放，撤回只在同步返回后、读取结果前注入。`drain` 已取得修订 2 回执。B 持原完整条件撤回报 Conflict。停止另撤回替换或刷新结果至修订 3。核原回执、观察取消及旧解析器仅退出一次。迟到的源修订 77 不得覆盖刷新值 42、改写未刷新值 −1 或复活目标。 |
| T13 | [`TargetDisposalJoinsOneWithdrawalAcrossThePublicationGate`](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeDrainTests.cs) | 8 | `prepared` 在取锁前，`published` 在释放调用返回后，`drain` 已重取撤回回执。两次释放与显式撤回共用同一退役，解析器实际退出前均不能完成清理。 |
| T14 | [`TargetPoolChangeRetainsTheSubmittedStreamAndCancelledHandshakeUntilBothExit`](../../../test/SharpLink.IntegrationTests/NodeV5TargetPoolChangeTests.cs)，`operation` 同 T11 | 48 | 仅排空中，核所有条件的直接和 Try 入口。已取回执，旧流仍在原命名管道会话，另一条握手已取消，传输的 `DisposeAsync` 尚未完成。此时注入带宽限期的停止、原条件刷新或取消 A。核新路由、独立撤回和选择次数。旧流退出仅归还一个名额，回执和停止仍等握手清理。分段核对 `RemainingCalls`、`RemainingStreams` 和 `ReferencesReleased`。最后核实际释放及运行中节点的总容量恢复。 |
| T15 | [`TargetWritersWithoutAConditionObserveTheLastCommittedSnapshot`](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeBarrierTests.cs) | 6 | 直接或 Try 在第一次替换后省略条件，分别替换、刷新或撤回。最早的解析器仍在运行，核两份独立回执、后提交的回执先释放、旧解析器不能改写当前目标。 |
| P4 | [`SynchronousPolicyUpdatesRecheckInsideTheGateAndDeliverTheWinningReceipt`](../../../test/SharpLink.IntegrationTests/NodeV5SynchronousPolicyChangeTests.cs) | 108 | `afterCommit=false/true` 对应取锁前及同步返回后、读取结果前。B 带原修订号写 22，A 写 11。核停机 InvalidState、冲突或原令牌，以及发布后的值、历史和原回执。 |
| P5 | [`PolicyChangeChecksPreexistingWritersAndImmediateRetirement`](../../../test/SharpLink.IntegrationTests/NodeV5SynchronousPolicyChangeTests.cs) | 108 | `before/immediate`。B 先行时旧条件冲突，省略条件的 A 采用新修订，核两笔不同操作。交付后立即干预，核零剩余、已释放、两种历史查询仍为原对象。 |
| P6 | [`AdmissionChangePreservesTheBusyUnaryAndStreamUntilPhysicalReturn`](../../../test/SharpLink.IntegrationTests/NodeV5AdmittedChangeTests.cs) | 6 | 保持两个身份的网关租约，暂停一元调用和服务端流。上限初始 3，A 写 1，B 写 2。运行中按 2、1、0 个旧调用逐次填满可用名额并核超额拒绝、分区和归还。停止时核独立的服务撤回、旧调用结果、末项、释放一次。 |
| P7 | [`CompressionChangePreservesBothDirectionsOfAnAdmittedDuplexAttempt`](../../../test/SharpLink.IntegrationTests/NodeV5AdmittedChangeCompressionTests.cs) | 12 | `responses=false/true`。双工首项往返后暂停输入，阈值初始 1024，A 写 8192，B 写 2048。核旧流末项双向压缩、终止与容量归还，未停机时以 1536、4096 字节的新调用区分三种策略及反向编码。 |
| I4、I5 | [`InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection`](../../../test/SharpLink.IntegrationTests/NodeV5InterceptorChangeBarrierTests.cs)，依次为 `outbound=false/true` | 192 | 同向和反向 B 分测。`prepared` 暂停锁外枚举末尾，预取消与完整旧条件不枚举。核共享修订和双向调用，仅被替换方向的旧链退役。`draining` 在开始等待且新链已处理调用后注入。核观察取消、原流尾项和仅一次释放。 |

- [目标夹具](../../../test/SharpLink.IntegrationTests/NodeV5TargetChangeFixture.cs)的 T11、T12、T14 各有八个 `operation`，由 `replace/remove` 各接 `Stamp/Number/Implicit`，`refresh` 接 `Stamp/Implicit`。T10–T13 均为空端点。T12、T13 挂起旧解析器，不能据此推断非空池预热、拨号容量或旧连接关闭次数。预热、拨号和容量另核 T3–T9、T14。
- T14 另对照 [RFC-515](./RFC-515-topology.md)。替换和刷新后 B 在原所有者上用旧条件竞争。撤回后先同名重建，B 针对新所有者使用原完整条件，核旧代理隔离和跨所有者拒绝。T12、T14 都用原所有者的旧条件另试撤回，必须报告 Conflict。
- P4、P5 的 `policy=admission/request/response` 分别核 `MaxCalls`、请求和响应的 `MinimumPayloadBytes`。两项压缩同时核反向阈值不变，B 与 A 写同方向。跨向修订另查 P3。P4、P5 无在途调用。P6、P7 分别核对在途计数和既有双工编码。
- P6、P7 共用 `ChangeWithCallsAsync`。A 直接写数字修订，B 用 Try 写同一数字。`published=false/true` 为取锁前及同步返回后、读取结果前，各交叉停止、竞争和写者取消。分别核失败、唯一胜者、策略值、修订、按所有者过滤的历史、立即退役与原回执。停机保留宽限期供旧调用自然完成。无策略排空等待，未暂停锁内交换。
- [拦截器夹具](../../../test/SharpLink.IntegrationTests/NodeV5InterceptorChangeFixture.cs)使用双向管道。早期停止先完成停机，不启动旧流。后两阶段停止保留宽限等待旧流，宽限耗尽另查 I3。准备前省略条件的 A 在 B 之后可顺序提交。

### 模块和会话

| 编号 | 方法与参数 | 组数 | 屏障和断言 |
| --- | --- | ---: | --- |
| M2 | [`ModuleImportKeepsIndependentOwnersAcrossPublication`](../../../test/SharpLink.IntegrationTests/NodeV5ModuleChangeTests.cs) | 10 | `before/prepared/committed` 各三种事件。核清单读数、锁外枚举、停机拒绝、原令牌和引用计数。交换后通过同图先行导入，挂起已登记但未归还私有候选依赖的写者。另测 `prepared/replaceDependency` 重建借用图，原候选报 Conflict。 |
| M3 | [`ModuleDisposalReturnsOnlyItsOwnReference`](../../../test/SharpLink.IntegrationTests/NodeV5ModuleChangeDisposalTests.cs) | 6 | `before/entered/committed` 各两种事件。取锁前或摘除句柄后、归还图引用前干预。重复释放只减一份，兄弟引用保留至节点释放。 |
| M4 | [`ModuleChangesPreserveTheWithdrawnProxyCall`](../../../test/SharpLink.IntegrationTests/NodeV5ModuleChangeDrainTests.cs) | 5 | `import` 三种事件，`dispose` 无取消。挂起出站拦截器，撤回旧导入，导入分支先取回新图句柄。核再次导入的图身份和旧代理拒绝新调用。停机时调用方收到 Unavailable，节点释放仍等拦截器退出。 |
| C3 | [`PeerPreferenceChecksStopCancellationAndRevisionBeforeSending`](../../../test/SharpLink.IntegrationTests/NodeV5PeerCompressionChangeTests.cs) | 16 | `before/timer` 分别在入口前和签号后创建控制定时器时干预。核停机 Unavailable、取消原令牌、未发帧和取消后的下一序号。同号异值先到则 A 报 ProtocolViolation。公开 B 先得 1 或抢先确认 2，核 A 得 2 和实际编码。 |
| C4 | [`PeerPreferenceKeepsTheAcknowledgedResultAndExistingDownload`](../../../test/SharpLink.IntegrationTests/NodeV5PeerCompressionChangeTests.cs) | 16 | `acknowledged/stream` 分别在读取确认后暂停定时器释放、交付后保持旧流。核 A 仍得 1、同号异值被拒、新号 2 可写、停止等待控制或旧流。核旧流余项保留原编码、新下载和容量。 |
| C5 | [`PeerPreferenceDistinguishesAnInFlightControlFromLocalAcknowledgement`](../../../test/SharpLink.IntegrationTests/NodeV5PeerCompressionChangeTests.cs) | 8 | `holdReply=false/true` 仅交叉停止和取消。扣住请求时停接收端，核 Unavailable 应答。扣住成功答复时停发起端，核仍得 1。两处取消均核原令牌、远端成功答复、后续下载和新号 2。 |

[模块夹具](../../../test/SharpLink.IntegrationTests/NodeV5ModuleChangeFixture.cs)通过资产引用锁固定归还前的时点。M4 保留的是旧图的实际操作，导入本身没有旧资源排空句柄。[会话夹具](../../../test/SharpLink.IntegrationTests/NodeV5PeerCompressionChangeFixture.cs)用 `reverse=false/true` 切换方向。C5 的成功答复仍在途中时，本地等待可取消。C4 已读确认后取消必须保留结果。不能把两者视作同一个交付时点。

## 补充断言索引

以下方法也位于同一测试项目，除注明外均属 `NodeV5Tests`。保留原用例的参数、并发顺序和覆盖边界。

### 服务、组与灰度

| 编号 | 测试方法 | 已定位的断言和边界 |
| --- | --- | --- |
| S1 | `StopOnEitherSideOfFinalDialerPublicationDrainsExactlyOneService` | 两种启动顺序下，已返回实例注册撤回到修订 2，借入对象未释放。停止后 Try 创建返回 InvalidState。 |
| S2 | `RevisionAndRolloutConflictHaveOneWinner` | 跨暴露重复创建报 AlreadyExists。暂存时替换报 RolloutInProgress。单服务替换与撤回携同一数字竞争，一胜一 Conflict，未固定谁先进入或交换。 |
| S3 | `StopDuringListenerPreparationDrainsPublishedChangesAndReleasesStartWaiters` | 已完成实例替换后停止，Draining 中再替换被拒，停止后撤回取到修订 3。暂停的是监听器。 |
| S4 | `TypedPublicationKeepsItsOwnContractAfterExplicitImportEnds` | `stage=false` 两种替换后，实例 Try 替换用旧完整条件报 Conflict。`stage=true` 分支经过晋升。 |
| S5 | `ServiceChangeConditionsRejectForeignEpochsAndRecreatedOwnersAtTheSameNumber` | 跨 Epoch、所有者、默认条件被拒。工厂替换后旧条件撤回报 Conflict，同名重建不接受旧所有者。预取消与空实例或异主条件叠加，有效输入另查 S14。 |
| S6 | `StopDuringStartupDecidesPreparedReplacementAtCommit` | `stopFirst=true` 暂停内部 `Change` 构造器，停止先行则拒绝，释放须等待准备退出。另一分支已等旧代退役才停止。 |
| S7 | `JsonRpcGatewayTests.V5NodeStopCancelsCurrentAndDisplacedGatewayWorkAndWaitsForTheirPhysicalTails` | 实例替换后旧回执被历史淘汰，新旧网关工作仍参与停止。迟退租约归还前节点释放未完成。 |
| S8 | `RemovedServiceStillValidatesFactoryLifetimeBeforeReportingAConflict` | 撤回后合法工厂以旧数字替换报 Conflict，非法生命周期仍报参数错误。 |
| S9 | `NodeDisposalJoinsCatalogClockAfterTransportDrain` | 撤回后目录时钟被挂起，停止时退役已结束，节点释放仍需等待时钟。 |
| S10 | `RetirementOverflowKeepsRecentFailuresAndJoinsOutstandingCleanup` | 服务撤回后仍持有旧租约，停止不得越过它。重复释放仍能观察原清理异常。 |
| S11 | `CatalogNotificationCannotSplitAWithdrawalIntoTwoDrainReceipts` | 旧调用存续时目录通知触发再次撤回，操作 ID、退役对象相同。第二次没有显式传入旧修订。 |
| S12 | `ReplacementPreservesOldStreamUntilPhysicalRelease` | 等待观察者取消后旧流继续，新调用走新代，旧实例释放一次。撤回后重复撤回取得原回执，重新注册后处置旧句柄不影响新所有者。 |
| G1 | `ConflictOnLastGroupServiceDoesNotPublishAnyEarlierMember` | 最后一个服务预先被占用，整组创建失败，前面各契约仍可逐项创建。 |
| G2 | `WithdrawalBetweenPreparationAndPublicationRejectsTheWholeServiceGroup` | 内部准备后撤回模块依赖，候选修订仍为 0。同契约的创建竞争另查 G6。 |
| G3 | `StaticGroupUsesItsSeparateContractManifestBeforeAndAfterStart` | 创建后重复创建被拒，整组替换用 0 对当前 1 报 Conflict。修订 0 未实际发布。 |
| G4 | `GroupOverrideRebindsOnlyItsContractAndCompetesWithWholeRemoval` | 旧流退出后，局部替换与整组撤回同步起跑，修订仅进一，胜者回执等于 LastChange。无确定先后。 |
| G5 | `InterruptedGroupUpgradeNeverPublishesThePreparedRevision` | `cancel`、`stop`、`withdraw` 通过内部 `Change` 在准备完整组后中断。撤销的是模块依赖，同组写入另查 G7。停止分支另核节点释放等待准备者。 |
| R1 | `StructuredRolloutChangesShareRevisionChecksAndPropagateInvalidInputAndCancellation` | 工厂暂存后实例再暂存报 RolloutInProgress。预取消 Try 丢弃。权重成功后旧修订更新健康被拒。晋升与丢弃同起点一胜一冲突，未固定交错。 |
| R2 | `CoordinatedPromotionCannotAdoptARevisionChangedByTheExpiryClock` | 正反两向、发起和批准两端，时钟重入同修订改权。检查本端 Conflict 或远端错误，原候选身份保持。 |

### 目标、节点策略与相邻入口

| 编号 | 测试方法 | 已定位的断言和边界 |
| --- | --- | --- |
| T1 | `TargetChangeResultsShareReceiptsAndProtectThePublishedRevision` | 未启动创建被拒，停止时的创建另查 T10。同名创建、旧数字替换和撤回均不能覆盖当前目标，重复撤回复用回执。 |
| T2 | `TargetChangeResultsPreserveCancellationArgumentsAndResolverFailures` | 四个 Try 入口预取消均核原令牌，注册表及修订不变。解析器抛出的四类异常在直接与 Try 入口均核对象身份。 |
| T3 | `TargetChangeRechecksBudgetAndRevisionAfterCopyingEndpoints`、`TargetCommitRechecksOwnerRevisionAndCancellationAfterClockReturns` | 前者两种入口在复制时取消、超时或撤回，核无额外拨号。两条超时路径均须返回 DeadlineExceeded。后者直接替换在最终时钟读取中取消、撤回或再替换，核原快照或唯一赢家。 |
| T4 | `TargetRevisionRetiresInfiniteWarmupAndResolverWithoutClockProgress` | 挂起解析与预热，再 `stop`、`remove` 或 `replace`。两名旧写者都报 Conflict。停止后取回撤回回执，拨号和解析都返回才完成清理。 |
| T5 | `TargetCancelledCandidateRetainsItsOnlySlotUntilPhysicalRelease` | 预热期间用户取消，核原令牌、旧修订仍就绪、迟退拨号仍占位。 |
| T6 | `TargetChangeKeepsItsReceiptWhenInterruptedDuringDeadlineCleanup` | `replace/tryReplace/refresh/tryRefresh` 各交叉 `stop/remove/cancel`。交换后、结果交付前挂起定时器释放，原回执与历史同一对象。后续撤回使用修订 2，持有独立回执。 |
| T7 | `TargetShrinksBehindAStreamAndChargesTheOldConnectionUntilItCloses` | 旧流排空期间，新修订上的再替换因容量不足被拒。旧流期间的原条件竞争另查 T14。 |
| T8 | `ResolverCancellationIsIsolatedFromThrowingAndBlockingCallbacks` | 仅取 `cancel=true`。解析和通知回调仍被阻塞时，直接刷新已收到用户取消，原修订未变。 |
| T9 | `TargetExpiryCancelsWarmupAndConcurrentDisposalJoinsOnePhysicalRetirement` | 32 次释放与显式撤回共用一次退役。旧修订撤回在物理尾部未结束时报 Conflict，重复释放加入同一任务。未固定首个撤回者。 |
| P1 | `SynchronousPolicyUpdatesRejectCancellationAndStop` | `admission/request/response` 各核直接及 Try 的原令牌、停机 InvalidState、修订、策略值与历史不变。 |
| P2 | `SynchronousPolicyUpdatesKeepOneReceiptForCompetingWriters` | 三组参数各用同一数字起跑，两次 Try 中唯一成功，另一次 Conflict。旧完整条件直接和 Try 均拒绝。同步返回后、观察结果前取消，另核后续停机仍可查两份回执、剩余数为零和释放完成。未暂停在锁内交换前。 |
| P3 | `FirstPolicyWritesCheckTheirDomainAndRecheckTheRevisionAfterEnumeration` | 三个修订 0 不可跨域。响应写后旧条件请求压缩冲突。错误域不触发枚举，入站枚举内出站写胜出，原入站写冲突。 |
| I1、I2 | `InterceptorReplacementChecksTheRevisionAndLifecycleAfterEnumeration`、`OutboundInterceptorReplacementChecksTheRevisionAndLifecycleAfterEnumeration` | 分别挂起入站、出站枚举。`stop/cancel` 核拒绝及原令牌。`inbound/outbound` 令同向或反向写获胜后取消赢家令牌，原写冲突，历史仍含赢家。同向分支还核旧流未释放、继续走旧链。交换后与排空中以赢家为 A，取消发生在回执到手后，旧写者已在枚举中。 |
| I3 | `StopGraceInterruptsAnOutboundReplacementWithoutAWireCall` | 标量和流均保留旧出站链至停止宽限结束，处理器退出后退役完成，业务调用者令牌未取消。 |
| M1 | `ConcurrentImportsShareOneGraphAndReportTheLastDependent` | 16 次申请并发起跑，共享资产、独立计数。最后一份导入撤销后仍因依赖报 InUse，依赖释放才归零。未固定交换先后。 |
| C1 | `DownloadKeepsItsCompressionDecisionAcrossLiveUpdates` | `peerPreference=true` 在两个方向核并发确认、旧号和同号重放、同号异值拒绝及长流。其余两例核节点响应压缩。 |
| C2 | `OutgoingControlCapacityRejectsBeforeSendingAndRecoversAfterCancellation` | 已发偏好查询取消后归还控制名额，迟到应答不能消耗新事务。未固定远端交换时点。 |

## Linux 逐例复核

`333a708e`，Debian 13 x64，.NET 10.0.16，TUnit 1.90.6。按测试声明展开具名实参并重建标识与显示名，核对 4,667 条发现记录、3,185 条入选记录、执行结果和逐例跟踪。下表只计矩阵的 32 个方法、41 个编号，按参数去重。

| 准备前 | 交换前 | 交换后 | 排空中或即时 | 合计 |
|---:|---:|---:|---:|---:|
| 547/547 | 549/549 | 548/548 | 583/583 | 2,227/2,227 |

- 其中 228 组为即时核对。另有 52 个补充方法，补充表内 84 组及文末 24 组均通过。T8 的 `cancel=false` 另列，不计入这 108 组。
- C3 的两组、C5 的四组及 R11 的四组指定取消均通过。R12 的 12 组均核对本地提交后的回执。协调晋升另测[期限与计时器](../../../test/SharpLink.IntegrationTests/NodeV5CoordinationTimerTests.cs)，4 组到期和 8 组定时器释放抛错均通过，不计入主矩阵。
- 原始报告 `SharpLink.IntegrationTests-linux-net10.0.tunit-report.json` 的 SHA-256 为 `96b272c3f652a5e19d6f4c5de3be24820aa44fc1c4b93b4855ba4d442a921f40`。同批次提交、程序集摘要及前后复核另存。报告能定位断言与通过状态，未逐步记录所有业务操作 ID、双方快照及屏障通过顺序。

## 同版签收还需保留的证据

`be28752b` 调整了控制请求及本地提交前协调晋升的取消异常。逐向复核 C3 的 `timer/cancel`、C5 两种 `holdReply` 的取消分支共 6 组，以及 R11 的 `approval/cancel` 共 4 组。异常须携带调用方令牌。已提交的 R12 仍须核原回执和恢复状态。上述改动的执行结果待核。

1. **修订与历史**　S5 外另查 `GroupChangeConditionsApplyToWholeAndPartialReplacements`、`RolloutChangeConditionsFollowTheOwnerOnlyWhileTheCandidateIsActive`、`TargetChangeConditionsKeepLocalAndResolverRevisionsIndependent`。核所有者、候选、解析器调用次数及源修订过期时直接返回 `null`、Try 返回 Conflict。`ChangeLookupReportsEvictionAndDrainDoesNotMaskCleanupTimeouts` 核第 256 项仍能查首条，第 257 项后首条为 Unknown，清理抛出的 TimeoutException 保持原样。
2. **取消、期限与释放**　S12 核取消 `WaitAsync`。另查 `GraceExpirySignalsOnlyRetiredCallsAndNeverReleasesTheirLeasesEarly`、`JsonRpcGatewayTests.V5RetirementCancelsTheGatewayWaitAndKeepsItsDetachedHandlerAlive`，分开记录取消观察、宽限耗尽、一次超限事件及实际归还。目标框架超时和预热容量按 `DirectTargetChangesReportFrameworkDeadlinesAndRetainPhysicalTails`、`TargetChangeResultsDistinguishPreparationTimeoutAndWarmupCapacity` 核 DeadlineExceeded、Unavailable，区别于 T2 的解析器异常。

   排空夹具另见 `RetiredModuleKeepsContractUntilStreamEnumeratorFinishesDisposal` 的组撤回和 `ExplicitGenerationsCoexistAtZeroWeightAndNeverRedirectAfterRetirement` 的晋升旧流。健康更新后旧窗口迟到见 `CandidateHealthSuspendsOnlyTheAffectedBindingAndOldSamplesCannotPolluteReset`。这些断言没有单独注入三类写入事件。

3. **扩展回调**　`CoordinatedPromotionAndRecoveryReadApplicationClocksOutsideTheNodeLock` 让独立线程在两端时钟回调期间读节点，I1/I2 在暂停枚举时允许另一写者完成。其余域仍需按实际扩展点核对清单、依赖查询、解析器、配置枚举、时钟、通知与释放。只有同线程重入不足以排除可重入锁。同步入口可在互斥区前固定原修订，交换完成后先触发事件再观察已返回的结果。没有确定时点的压力竞争须保留部分覆盖标记。
4. **本地提交与远端恢复**　`ReconnectChecksBothPublicationInventoriesAfterInterruptedPromotion` 核正反向在控制子操作 10、11、12 处断开，按实际参数检查两端主代、租户隔离及重连库存。`CoordinatedTimeoutAfterLocalPublicationKeepsTheReceiptAndOldStream` 核本地回执仍可查、`PeerReady=false`、`RecoveryError=DeadlineExceeded` 与旧流最终释放。分别保存协调操作 ID 和本地回执操作 ID。断线或到期不能填用户取消格。

逐例记录至少要能从「入口与重载、阶段、事件、条件类型、调用方式」回查到提交、平台、目标框架、完整方法名与参数、结果及报告位置。保留实际屏障到达顺序、双方返回值或异常、前后修订、回执和最终资源状态。找不到对应参数、跳过、失败和未执行分列，禁止按套件总数推断。

## 逐例记录与复核

集成测试把每个主矩阵用例的观察记录写在原生 TUnit JSON 的 `groups[].tests[].output` 中。唯一的 `RPC_CHANGE_V1 ` 行是按观察顺序排列的 JSON 数组。首项 `case` 取自当前测试的原生标识和显示名，显示名包含本行实参。`before`、`interrupt`、`after` 标明初始状态、干预点与最后一次核查。并发方的观察顺序只反映测试实际读到的先后，异步写者的返回时点与实际发布时点分别记录。

- 具体回执记录操作 ID、发布世代、所有者、修订、涉及的契约和退役状态。多次观察同一回执时，退役状态可以推进。未成功发布的操作没有成功回执。模块引用和会话偏好分别保留实际的引用计数和控制交互，后者区分对端已回复与本地任务收到的确认号。
- 完整验收在 [release_tests.py](../../../eng/release_tests.py) 中逐例核查执行结果与跟踪，再对 32 个方法的 2,227 个标识和显示名比较指纹。记录缺失、串例、顺序破损、观察取消不完整或回执身份不一致都会阻断签收。重放使用相同检查。PR 会话作业分别在 Node 和全量两份报告执行同样的矩阵校验。原始报告包含方法、参数、事件和跟踪，签收文件只保留已有的整份报告摘要。
- 同一夹具的补充方法可以带有记录，单独统计。选跑结果只能证明选中的用例。正式签收继续要求同一提交和同一工作流尝试的完整测试与原生报告。
