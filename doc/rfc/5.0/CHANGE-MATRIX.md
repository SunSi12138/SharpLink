# RFC-512　配置写入屏障验收矩阵

按 [RFC-512「验收」](./RFC-512-control-plane.md#验收) 和 [5.0 Server 公开接口](../../../eng/public-api/5.0.0/SharpLink.Server.api.txt) 逐项核对。基线为 `5de7e634`，P1、P2、I1、I2 另按 `cb9a5d1e` 核对。下表索引测试源码中的断言，**没有记录执行结果**。签收时还需同一候选版本的逐例报告，参见[验收证据索引](./TEST-EVIDENCE.md)。

## 读表和复测

把待测写入记作 A。每个阶段按 **停止 / 同修订写者 B / 取消 A 的令牌** 的顺序列三项。每次只注入一种事件。例如目标刷新交换前的 `T4 / T4 / T8`，需分别核对 T4 的停止、T4 的竞争、T8 的用户取消。

| 阶段 | 事件位置 | 必核结果 |
| --- | --- | --- |
| 准备前 | 保存条件后、A 进入前。B 先提交，A 仍用旧条件 | 已停机不接受新发布。重复撤回与旧条件冲突分开。预取消核对原令牌。完整旧条件不得触发清单读取、拦截器枚举或解析器。 |
| 交换前 | A 已开始准备并固定修订，尚未交换。暂停准备或最后一次外部回调 | 停止或取消胜出时拒绝发布，候选及迟退任务均有归属。B 胜出则 A 不得重取修订覆盖 B。检查旧路由、资产、拨号和实际释放。 |
| 交换后 | A 已发布，优先停在交付句柄或回执前。B 仍带 A 开始时的条件 | A 必须交付原结果。核对发布者、所有者、修订、目录及可查的原回执。B 不得再提交。停止引起的后续撤回另计，取消不得回滚。 |
| 排空中 | 已取得 A 的结果，显式保持旧调用、流、连接或清理任务未退出 | 分别注入三种事件，复核回执、旧租约和最终释放次数。另用独立令牌取消 `WaitAsync`、`DrainAsync` 的观察，核对仍可继续等待。 |

- **缺** 表示未定位到该格的专门断言。**～** 表示仅部分相关，仍需补测，例如内部提交路径、无固定先后的双写、使用新条件的后续写入。编号对应下方方法和参数，适用范围以方法的实际调用为限。同步返回后才触发的事件只能证明返回后的行为，不能证明交付前的交错。一个编号不能替代同格其他重载、直接与 Try 两条路径或其他域。
- **即** 代表没有被置换资源的排空窗口。三个事件均改在提交后立即注入，有回执时核验零剩余、已释放及结果稳定。只有句柄时核验原句柄及所有权。`即缺` 表示还缺这些断言。**无** 只用于入口没有该参数的情形。
- 同修订指相同的 `PublisherEpoch`、`RegistrationId` 和 `Revision`。创建没有前置修订，改用同契约或同名目标争夺首次所有权，重复者应为 `AlreadyExists`。仅数字条件默认来自接收者。省略条件的竞争须在 A 已读取修订后安排 B。不要将异域、跨代次、不同解析源修订、定时器到期或停止观察当成同修订竞争或用户取消。
- 矩阵列出直接方法，除另注外均需核其同名 `Try…Async`。对照 [RpcChangeExtensions](../../../src/SharpLink.Server/Node/RpcChangeExtensions.cs) 的 `expectedChange`、实例方法的 `expectedRevision` 和省略条件三种情况。创建无条件重载，目标刷新只有完整条件和省略条件。预期拒绝核 `RpcChangeException.Code` 与 `ChangeResult.Code`，参数错误、调用方取消及解析器异常另验。

## 服务与灰度

| 写域与入口 | 准备前 | 交换前 | 交换后 | 排空中 |
| --- | --- | --- | --- | --- |
| 单服务创建 · `SharpLinkNode.CreateServiceAsync<T>(实例)` | S1 / S2 / 缺 | 缺 / 缺 / 缺 | S1 / S2 / 缺 | 即缺 |
| 单服务创建 · `CreateServiceAsync<T>(工厂, 生命周期)` | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 即缺 |
| 整组创建 · `CreateServiceAsync(Assembly)` | 缺 / G1 / 缺 | 缺 / ～G2 / 缺 | 缺 / G3 / 缺 | 即缺 |
| 单服务替换 · `RpcService<T>.ReplaceServiceAsync(实例)` | S3 / S4 / ～S5 | ～S6 / ～S2 / 缺 | S3 / ～S2 / 缺 | S7 / 缺 / 缺 |
| 单服务替换 · `ReplaceServiceAsync(工厂, 生命周期)` | 缺 / S8 / 缺 | 缺 / 缺 / 缺 | 缺 / S5 / 缺 | 缺 / 缺 / 缺 |
| 组内局部替换 · `RpcServiceGroup.ReplaceServiceAsync<T>(实例)` | 缺 / 缺 / 缺 | 缺 / ～G4 / 缺 | 缺 / ～G4 / 缺 | 缺 / 缺 / 缺 |
| 整组替换 · `ReplaceServiceAsync(Assembly)` | 缺 / ～G3 / 缺 | ～G5 / ～G5 / ～G5 | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 |
| 单服务撤回 · `RpcRegistration.RemoveServiceAsync` | S3 / S5 / ～S5 | 缺 / ～S2 / 缺 | ～S9 / ～S2 / 缺 | S10 / ～S11 / 缺 |
| 整组撤回 · `RpcRegistration.RemoveServiceAsync` | 缺 / 缺 / 缺 | 缺 / ～G4 / 缺 | 缺 / ～G4 / 缺 | 缺 / 缺 / 缺 |
| 暂存 · `RpcService<T>.StageServiceAsync(实例)` | 缺 / ～R1 / 缺 | 缺 / 缺 / 缺 | 缺 / ～S2 / 缺 | 即缺 |
| 暂存 · `StageServiceAsync(工厂, 生命周期)` | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 缺 / ～R1 / 缺 | 即缺 |
| 暂存 · `RpcServiceGroup.StageServiceAsync(Assembly)` | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 即缺 |
| 权重 · `RpcRollout.SetWeightAsync` | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 缺 / R1 / 缺 | 即缺 |
| 健康 · `RpcRollout.UpdateHealthAsync` | 缺 / R1 / 缺 | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 | 即缺 |
| 晋升 · `RpcRollout.PromoteAsync` | 缺 / 缺 / 缺 | 缺 / ～R1 / 缺 | 缺 / ～R1 / 缺 | 缺 / 缺 / 缺 |
| 丢弃 · `RpcRollout.DiscardAsync` | 缺 / 缺 / ～R1 | 缺 / ～R1 / 缺 | 缺 / ～R1 / 缺 | 缺 / 缺 / 缺 |
| 协调晋升 · `PeerSession.PromoteTogetherAsync` | 缺 / 缺 / 缺 | 缺 / R2 / 缺 | 缺 / 缺 / 缺 | 缺 / 缺 / 缺 |

[NodeRegistry](../../../src/SharpLink.Server/Node/NodeRegistry.cs) 的 `Change` 同步准备并提交，`Stage` 返回候选句柄。创建和暂存均通过 `Commit` 传入空退役集合，可从服务所有者取 `LastChange`。工厂在激活时调用，阻塞业务工厂不能定位发布前屏障。整组与局部更新共享组修订。暂存另核兼容性检查后重验修订。

[RpcService](../../../src/SharpLink.Server/Node/RpcService.cs) 的撤回、改权、晋升、丢弃及 [UpdateHealth](../../../src/SharpLink.Server/Node/NodeRolloutHealth.cs) 的检查和交换均为同步。改权和健康更新保留两代，退役集合为空。晋升使原主代退役，丢弃使候选退役，撤回应同时处理主代和暂存候选。相同灰度入口还须分别在单服务和服务组上验证。协调晋升另捕获灰度修订并返回 `RpcPromotionResult`，没有 Try 或显式条件重载。

## 目标与节点策略

| 写域与入口 | 准备前 | 交换前 | 交换后 | 排空中 |
| --- | --- | --- | --- | --- |
| 创建 · `SharpLinkNode.CreateTargetAsync` | ～T1 / T1 / T2 | 缺 / 缺 / 缺 | 缺 / T1 / 缺 | 即缺 |
| 替换 · `RpcTarget.ReplaceAsync` | 缺 / T1 / T2 | T4 / T3、T4 / T3、T5 | T6 / ～T6 / T6 | 缺 / ～T7 / 缺 |
| 刷新 · `RpcTarget.RefreshAsync` | 缺 / 缺 / T2 | T4 / T4 / T8 | T6 / ～T6 / T6 | 缺 / 缺 / 缺 |
| 撤回 · `RpcTarget.RemoveAsync` | T4 / T1 / T2 | 缺 / 缺 / 缺 | 缺 / ～T9 / 缺 | 缺 / T9 / 缺 |
| 准入 · `SharpLinkNode.UpdateAdmissionAsync` | P1 / P2 / P1 | 缺 / ～P2 / 缺 | P2 / P2 / P2 | 即 P2 |
| 请求压缩 · `UpdateCompressionAsync(responses: false)` | P1 / P2、P3 / P1 | 缺 / ～P2 / 缺 | P2 / P2 / P2 | 即 P2 |
| 响应压缩 · `UpdateCompressionAsync(responses: true)` | P1 / P2 / P1 | 缺 / ～P2 / 缺 | P2 / P2、P3 / P2 | 即 P2 |
| 入站链 · `ReplaceInterceptorsAsync(outbound: false)` | 缺 / 缺 / 缺 | I1 / I1、P3 / I1 | 缺 / ～I1 / I1 | 缺 / ～I1 / I1 |
| 出站链 · `ReplaceInterceptorsAsync(outbound: true)` | 缺 / 缺 / 缺 | I2 / I2 / I2 | 缺 / ～I2 / I2 | I3 / ～I2 / I2 |

[NodeTargets](../../../src/SharpLink.Server/Node/NodeTargets.cs) 的 `CreateTargetAsync` 同步复制配置并发布初始句柄，修订为 1，没有旧池和创建回执。核对同名查询的对象身份及停止后原句柄上的独立撤回。创建在复制后检查取消，T2 不能证明没有枚举。替换、刷新经 `ChangeAsync` 准备，`PublishTarget` 同步交换或撤回。即使池为空，也须核对尚未返回的解析、预热和物理清理任务。T6 的后续撤回使用**新**条件，待补带旧条件的第二写者。

[UpdateAdmissionAsync](../../../src/SharpLink.Server/Node/NodeAdmission.cs) 和 [UpdateCompressionAsync](../../../src/SharpLink.Server/Node/PeerCompression.cs) 同步验证并在节点锁内复核修订，使用 `new Retirement([])`，无旧租约交给回执。前者不清零在途计数，后者两个方向共享修订。[ReplaceInterceptorsAsync](../../../src/SharpLink.Server/Node/NodeInterceptors.cs) 也同步返回，但在锁外枚举，旧链可被调用或流保留，排空列必须单测。入出站共享修订，只有被替换方向的原链退役。

## 释放入口与相邻写操作

| 入口 | 准备前 | 交换前 | 交换后 | 排空中 |
| --- | --- | --- | --- | --- |
| `RpcRegistration.DisposeAsync` · 单服务 | ～S10 / S12 / 无 | 缺 / 缺 / 无 | 缺 / 缺 / 无 | 缺 / 缺 / 无 |
| `RpcRegistration.DisposeAsync` · 整组 | 缺 / ～G4 / 无 | 缺 / 缺 / 无 | 缺 / 缺 / 无 | 缺 / 缺 / 无 |
| `RpcTarget.DisposeAsync` | 缺 / T9 / 无 | 缺 / ～T9 / 无 | 缺 / ～T9 / 无 | 缺 / T9 / 无 |
| `SharpLinkNode.ImportModuleAsync` | 缺 / ～M1 / 缺 | 缺 / ～M1 / 缺 | 缺 / ～M1 / 缺 | 缺 / 缺 / 缺 |
| `RpcModule.DisposeAsync` | 缺 / ～M1 / 无 | 缺 / 缺 / 无 | 缺 / ～M1 / 无 | 缺 / ～M1 / 无 |
| `PeerSession.SetResponseCompressionAsync` | 缺 / 缺 / 缺 | 缺 / ～C1 / ～C2 | 缺 / C1 / 缺 | 缺 / ～C1 / 缺 |

- 服务和目标的释放入口没有显式条件，也没有 Try。它们以空修订调用撤回并等待已有或新建的 `WhenReleased`。用显式撤回、重复释放和停止竞争，核对共享一次清理。服务释放使用异步等待，不能要求它返回的包装任务与底层任务引用相同。节点 [BeginStop](../../../src/SharpLink.Server/Node/SharpLinkNode.cs) 会撤回目标和服务。停止后带旧条件可冲突，使用撤回后的当前条件可取回既有回执。
- [模块导入](../../../src/SharpLink.Server/Node/NodeModules.cs) 在锁外加载，锁内复核后分配独立引用。[RFC-504](./RFC-504-module-catalog.md) 允许同一图有多名持有者。M1 用并发申请和最后一个依赖释放检查引用数。导入没有 Try、注册修订或退役回执，释放仅归还本引用。与 RFC-512 通用创建契约的适用边界仍需确认，排空列观察其他引用仍在使用时的行为，另补停机、取消、其他持有者迟退期间再导入的屏障。
- [会话响应偏好](./RFC-529-compression.md) 用递增序号和远端确认，未提供 Try、调用方指定修订或退役回执。用同号重放、旧号乱序及旧流持续读取复核，另补各阶段停止、用户取消和旧流期间控制应答的交错。会话关闭、释放绑定和调用准备归属连接或路由生命周期，不计作策略发布。

## 方法与断言索引

以下方法位于 [SharpLink.IntegrationTests](../../../test/SharpLink.IntegrationTests/)，默认测试类为 `NodeV5Tests`。参数化方法须按实际参数分别匹配。编号在多格出现时，核对同一执行内的不同断言或不同参数分支，不能将格数相加为通过例数。

### 服务、组与灰度

| 编号 | 测试方法 | 已定位的断言和边界 |
| --- | --- | --- |
| S1 | `StopOnEitherSideOfFinalDialerPublicationDrainsExactlyOneService` | 两种启动顺序下，已返回实例注册撤回到修订 2，借入对象未释放。停止后 Try 创建返回 InvalidState。 |
| S2 | `RevisionAndRolloutConflictHaveOneWinner` | 跨暴露重复创建报 AlreadyExists。暂存时替换报 RolloutInProgress。单服务替换与撤回携同一数字竞争，一胜一 Conflict，未固定谁先进入或交换。 |
| S3 | `StopDuringListenerPreparationDrainsPublishedChangesAndReleasesStartWaiters` | 已完成实例替换后停止，Draining 中再替换被拒，停止后撤回取到修订 3。暂停的是监听器。 |
| S4 | `TypedPublicationKeepsItsOwnContractAfterExplicitImportEnds` | `stage=false` 两种替换后，实例 Try 替换用旧完整条件报 Conflict。`stage=true` 分支经过晋升。 |
| S5 | `ServiceChangeConditionsRejectForeignEpochsAndRecreatedOwnersAtTheSameNumber` | 跨 Epoch、所有者、默认条件被拒。工厂替换后旧条件撤回报 Conflict，同名重建不接受旧所有者。预取消与空实例或异主条件叠加，缺有效输入对照。 |
| S6 | `StopDuringStartupDecidesPreparedReplacementAtCommit` | `stopFirst=true` 暂停内部 `Change` 构造器，停止先行则拒绝，释放须等待准备退出。另一分支已等旧代退役才停止。 |
| S7 | `JsonRpcGatewayTests.V5NodeStopCancelsCurrentAndDisplacedGatewayWorkAndWaitsForTheirPhysicalTails` | 实例替换后旧回执被历史淘汰，新旧网关工作仍参与停止。迟退租约归还前节点释放未完成。 |
| S8 | `RemovedServiceStillValidatesFactoryLifetimeBeforeReportingAConflict` | 撤回后合法工厂以旧数字替换报 Conflict，非法生命周期仍报参数错误。 |
| S9 | `NodeDisposalJoinsCatalogClockAfterTransportDrain` | 撤回后目录时钟被挂起，停止时退役已结束，节点释放仍需等待时钟。 |
| S10 | `RetirementOverflowKeepsRecentFailuresAndJoinsOutstandingCleanup` | 服务撤回后仍持有旧租约，停止不得越过它。重复释放仍能观察原清理异常。 |
| S11 | `CatalogNotificationCannotSplitAWithdrawalIntoTwoDrainReceipts` | 旧调用存续时目录通知触发再次撤回，操作 ID、退役对象相同。第二次没有显式传入旧修订。 |
| S12 | `ReplacementPreservesOldStreamUntilPhysicalRelease` | 等待观察者取消后旧流继续，新调用走新代，旧实例释放一次。撤回后重复撤回取得原回执，重新注册后处置旧句柄不影响新所有者。 |
| G1 | `ConflictOnLastGroupServiceDoesNotPublishAnyEarlierMember` | 最后一个服务预先被占用，整组创建失败，前面各契约仍可逐项创建。 |
| G2 | `WithdrawalBetweenPreparationAndPublicationRejectsTheWholeServiceGroup` | 内部准备后撤回模块依赖，候选修订仍为 0。缺同契约创建者在此处竞争。 |
| G3 | `StaticGroupUsesItsSeparateContractManifestBeforeAndAfterStart` | 创建后重复创建被拒，整组替换用 0 对当前 1 报 Conflict。修订 0 未实际发布。 |
| G4 | `GroupOverrideRebindsOnlyItsContractAndCompetesWithWholeRemoval` | 旧流退出后，局部替换与整组撤回同步起跑，修订仅进一，胜者回执等于 LastChange。无确定先后。 |
| G5 | `InterruptedGroupUpgradeNeverPublishesThePreparedRevision` | `cancel`、`stop`、`withdraw` 通过内部 `Change` 在准备完整组后中断。撤销的是模块依赖，仍缺同组写入。停止分支另核节点释放等待准备者。 |
| R1 | `StructuredRolloutChangesShareRevisionChecksAndPropagateInvalidInputAndCancellation` | 工厂暂存后实例再暂存报 RolloutInProgress。预取消 Try 丢弃。权重成功后旧修订更新健康被拒。晋升与丢弃同起点一胜一冲突，未固定交错。 |
| R2 | `CoordinatedPromotionCannotAdoptARevisionChangedByTheExpiryClock` | 正反两向、发起和批准两端，时钟重入同修订改权。检查本端 Conflict 或远端错误，原候选身份保持。 |

### 目标、节点策略与相邻入口

| 编号 | 测试方法 | 已定位的断言和边界 |
| --- | --- | --- |
| T1 | `TargetChangeResultsShareReceiptsAndProtectThePublishedRevision` | 未启动创建被拒，仍须测停止后创建。同名创建、旧数字替换和撤回均不能覆盖当前目标，重复撤回复用回执。 |
| T2 | `TargetChangeResultsPreserveCancellationArgumentsAndResolverFailures` | 四个 Try 入口预取消均核原令牌，注册表及修订不变。解析器抛出的四类异常在直接与 Try 入口均核对象身份。 |
| T3 | `TargetChangeRechecksBudgetAndRevisionAfterCopyingEndpoints`、`TargetCommitRechecksOwnerRevisionAndCancellationAfterClockReturns` | 前者两种入口在复制时取消或撤回，核无额外拨号。后者直接替换在最终时钟读取中取消、撤回或再替换，核原快照或唯一赢家。 |
| T4 | `TargetRevisionRetiresInfiniteWarmupAndResolverWithoutClockProgress` | 挂起解析与预热，再 `stop`、`remove` 或 `replace`。两名旧写者都报 Conflict。停止后取回撤回回执，拨号和解析都返回才完成清理。 |
| T5 | `TargetCancelledCandidateRetainsItsOnlySlotUntilPhysicalRelease` | 预热期间用户取消，核原令牌、旧修订仍就绪、迟退拨号仍占位。 |
| T6 | `TargetChangeKeepsItsReceiptWhenInterruptedDuringDeadlineCleanup` | `replace/tryReplace/refresh/tryRefresh` 各交叉 `stop/remove/cancel`。交换后、结果交付前挂起定时器释放，原回执与历史同一对象。后续撤回使用修订 2，持有独立回执。 |
| T7 | `TargetShrinksBehindAStreamAndChargesTheOldConnectionUntilItCloses` | 旧流排空期间，新修订上的再替换因容量不足被拒。须再验旧修订冲突。 |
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

## 同版签收还需保留的证据

1. **修订与历史**　S5 外另查 `GroupChangeConditionsApplyToWholeAndPartialReplacements`、`RolloutChangeConditionsFollowTheOwnerOnlyWhileTheCandidateIsActive`、`TargetChangeConditionsKeepLocalAndResolverRevisionsIndependent`。核所有者、候选、解析器调用次数及源修订过期时直接返回 `null`、Try 返回 Conflict。`ChangeLookupReportsEvictionAndDrainDoesNotMaskCleanupTimeouts` 核第 256 项仍能查首条，第 257 项后首条为 Unknown，清理抛出的 TimeoutException 保持原样。
2. **取消、期限与释放**　S12 核取消 `WaitAsync`。另查 `GraceExpirySignalsOnlyRetiredCallsAndNeverReleasesTheirLeasesEarly`、`JsonRpcGatewayTests.V5RetirementCancelsTheGatewayWaitAndKeepsItsDetachedHandlerAlive`，分开记录取消观察、宽限耗尽、一次超限事件及实际归还。目标框架超时和预热容量按 `DirectTargetChangesReportFrameworkDeadlinesAndRetainPhysicalTails`、`TargetChangeResultsDistinguishPreparationTimeoutAndWarmupCapacity` 核 DeadlineExceeded、Unavailable，区别于 T2 的解析器异常。

   排空夹具另见 `RetiredModuleKeepsContractUntilStreamEnumeratorFinishesDisposal` 的组撤回和 `ExplicitGenerationsCoexistAtZeroWeightAndNeverRedirectAfterRetirement` 的晋升旧流。健康更新后旧窗口迟到见 `CandidateHealthSuspendsOnlyTheAffectedBindingAndOldSamplesCannotPolluteReset`。这些断言没有单独注入三类写入事件。

3. **扩展回调**　`CoordinatedPromotionAndRecoveryReadApplicationClocksOutsideTheNodeLock` 让独立线程在两端时钟回调期间读节点，I1/I2 在暂停枚举时允许另一写者完成。其余域仍需按实际扩展点核对清单、依赖查询、解析器、配置枚举、时钟、通知与释放。只有同线程重入不足以排除可重入锁。同步入口可在互斥区前固定原修订，交换完成后先触发事件再观察已返回的结果。没有确定时点的压力竞争须保留部分覆盖标记。
4. **本地提交与远端恢复**　`ReconnectChecksBothPublicationInventoriesAfterInterruptedPromotion` 核正反向在控制子操作 10、11、12 处断开，按实际参数检查两端主代、租户隔离及重连库存。`CoordinatedTimeoutAfterLocalPublicationKeepsTheReceiptAndOldStream` 核本地回执仍可查、`PeerReady=false`、`RecoveryError=DeadlineExceeded` 与旧流最终释放。分别保存协调操作 ID 和本地回执操作 ID。断线或到期不能填用户取消格。

逐例记录至少要能从「入口与重载、阶段、事件、条件类型、调用方式」回查到提交、平台、目标框架、完整方法名与参数、结果及报告位置。保留实际屏障到达顺序、双方返回值或异常、前后修订、回执和最终资源状态。找不到对应参数、跳过、失败和未执行分列，禁止按套件总数推断。
