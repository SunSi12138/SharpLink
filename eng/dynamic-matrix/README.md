# 动态流故障重放、类型互读和冷暖诊断

在仓库的 .NET 11 SDK 下先构建当前提交的 Release 包。复用
`v5-packages.yml` 的 `packaged-node-footprint` 作业已下载的 `artifacts/nuget` 即可。
在该作业现有的两种目标框架上分别运行下面的命令，把 `net10.0` 换成对应的
`matrix.framework`，把输出加入该作业的动态客户端归档。每次使用新输出路径。

```sh
python3 -B -m unittest eng.tests.test_verify_v5_matrix
python3 -B eng/verify-v5-matrix.py artifacts/nuget --framework net10.0 --output artifacts/matrix-net10.0.json
python3 -B eng/verify-v5-matrix.py artifacts/nuget --framework net11.0 --output artifacts/matrix-net11.0.json
```

程序在临时目录内创建单独的 NuGet 缓存，核对依赖闭包、包提交、还原字节和生成器数量。
编译后逐个比对输出目录内的 SharpLink DLL 与对应包的目标框架资产，拒绝缺失、多余或字节不符的 DLL。
只在全部检查通过后创建 JSON。原有 `verify-v5-dynamic.py` 继续负责无契约 DLL 的 NativeAOT 验证。

## RFC-519 包外客户端计时

```sh
python3 -B -m unittest eng.tests.test_verify_v5_dynamic
python3 -B eng/verify-v5-dynamic.py artifacts/nuget --framework net10.0 --output artifacts/dynamic-net10.0.json
```

`results.emitted` 和 `results.aot` 分别记录无契约 DLL 的 JIT Emit 与 NativeAOT 解释客户端。
每个新客户端在认证完成后，计量首次列目录及取文档（`discovery`）、校验并创建视图（`create`）、
首次会话绑定（`prepare`）、创建计划（`plan`）、查找四个方法（`bindMethods`）和首次
`ProductAsync`（`coldUnary`）。访客授权检查与缺少 Emit 提供者的拒绝检查都在计时之外。
首次调用后预热 100 次，再串行采样 100 次。`ticks.latencies` 按调用顺序保留每次耗时，
`ticks.batch` 包含计时和循环开销，`meanUnaryUs` 由整批耗时除以采样数得到。
`ticks` 中所有计时均为 Stopwatch 原始差值，每秒刻度数见 `frequencyHz`。
`results.dispatches` 保存宿主实测的业务调用总数。该宿主还运行一次静态结果对照。
`results.runtimes` 保存宿主和两个客户端各自报告的实际框架、运行时标识和 JIT 或 NativeAOT 模式。
在 GitHub Actions 下，`run` 和 `attempt` 记录运行编号与尝试编号。本地执行时，未设置的编号为 null。
发布复核按编号下载 Linux 双框架报告，对照冻结包摘要和成功的验证步骤，重算计时并比对
静态结果、两种动态结果、调用次数和跨框架的 Merge 投影。缺少编号的报告不能用于发布复核。

下文的独立 JIT 矩阵按多轮计量静态、解释、Emit 三条路径，其中 `discover` 包含创建视图。

## 故障轨迹

`matrix` 在同一进程使用分离的 Node、真实命名管道、身份验证和受限服务。
访客无法发现或调用。静态代理、UTF-8 解释计划、强制 Emit 计划对同一个服务实现逐次重放。
每端的接收预算等于一个最大载荷，禁止批量信用。每个后端在最后一条轨迹中替换服务，
下一轮从新实例开始。每次断连使用单独连接。

- `SumAsync` 以反向插入的命名流验证参数槽，`PostAsync` 在服务端独立校验单向上传结果。
- `RowsAsync` 在首项前、末项后抛错，单项越界必须得到资源耗尽错误。
  旧服务退役且计划关闭后，已准入流仍需完整交付。断连必须报告不可用。
- `JoinAsync` 检查空流、重复枚举、输入先结束、输出暂停期间第二路继续、生产者首项前和前缀后失败、
  阻塞取消、重叠释放、额外信用与取消竞争。每个场景等待双端信用和服务端准入归零，
  核对服务进入和退出次数。未安装 Emit 提供者或跨计划传入参数向量时，必须在业务发送前失败。
  每个后端共 13 条轨迹，含两种确定的取消顺序。两者都先收到 7 和 −8，确认两端接收预留归零，
  再读取下一项输出。两种顺序都以实际拉取或令牌通知为屏障，不依赖计时。
  - `creditRace` 等右槽获得补充信用并进入第二次拉取，确认两端各预留一个窗口，
    在该次拉取尚未提交 9 时触发取消并等待右槽收到取消。
  - `cancelBeforeCredit` 在服务端右槽申请补充信用前暂停，确认输出端已预留一个窗口，
    输入端预留为零。客户端取消，服务端确认收到调用取消后才继续原生读取。
    客户端右槽没有第二次拉取，故 `right.Cancellations` 为零，单独在释放时记录
    `pausedCancellations` 为 1。服务端右槽的读取必须得到一次取消。
  - 每次在客户端和服务端（`server`）分别记录三个槽的项数、正常结束、读取取消和释放次数。
    两端的左槽都正常结束，输出都取消，六个枚举器各释放一次。这里验证两种先后顺序，
    不根据时钟推断两个网络帧同时到达。
- 另建 8 代 Emit 计划，每代在读者持有首项时关闭计划，再完整读完。
  保持解释视图存活，检查加载上下文的卸载通知及每代 Product 类型、程序集和上下文弱引用。
  成功要求三类存活数全为零。强制 GC 和故障重放均在计时进程之外。

## RFC-520 类型互读

`type-host` 和 `types` 在独立进程间使用同样的认证管道。生成器从 `ICatalog`
生成静态代理、服务、Codec 和发现 Schema，解释器和完整 Emit 客户端通过远端发现绑定
`EchoAsync`。每种目标框架运行相同的 12 组输入，单独记录在 `types` 中，不进入计时轮次。

- 每个 Catalog 都包含两层字典，覆盖空串键、区分大小写的键、无值和空字典、
  无值和存在的 `Listing?`，以及 null、零和非零库存。同一个 Guid 分别使用
  CLR 混合序与可移植 UUID 网络序。
- 同 ticks 的 Unspecified、Utc、Local 分别组合 `ImmutableArray<int>?`
  的无值、default、空和含极值的非空数组。静态与 Emit 各回显 12 次。
  UTF-8 JSON 回显前两种 Kind 共 8 次，核对 `null`、`{"$default":true}`、`[]` 与普通数组。
  对 Local 要求发送前拒绝偏移时间（InvalidArgument），读原始 Local 字节也必须拒绝
  （ProtocolViolation）。宿主精确核对 32 次业务调用。
- `types.client.result.layouts` 保存所有发现节点的 WireShape 布局编号。
  `rows` 保存各后端重编码响应的十六进制或 Local 拒绝结果。
  Emit 读取静态响应的编码并将结果作为 RPC 入参，解释器和 Emit 也交叉解码。
  Python 独立构造包含成员标签和逐项长度的完整向量，两种框架逐字节验证同一组期望值。

## 样本口径

这是 5.0 同版 JIT 的绝对值诊断。它不执行跨版比较，也不替代 RFC-530 的正式性能矩阵。
每一轮轮换起始后端。每个后端使用一对全新的静态宿主进程和客户端进程，管道内固定并发 1。
客户端先分别计量代理构造或发现、绑定准备、动态计划构造和方法查找。
首次调用按 Product、Rows、Sum、Post、Join 依次执行，共用已经准备好的连接；
进程启动和握手不计入首次调用。各方法首次完成后再逐方法预热并采样。
默认 5 轮、预热 100 次、记录 1000 次。每端核对精确调用数。
宿主和客户端分别记录本次连接的 `pipe`，每对进程必须匹配且各组不能重用。
`verify-v5-matrix.py` 的 `validate_results(data, framework, calls, warmup, rounds)`
从已保存的 JSON 重验故障轨迹、类型语料和各轮轮换次序、运行时、配对及样本，
再复算全部汇总值。默认配置下须有 15 对计量进程，每个宿主的每种方法都执行 1101 次。

`raw` 保存每轮全部调用耗时和输出流首项耗时，单位为微秒。
`summary` 对每轮用最近秩法求 P50、P99、P99.9，再对各轮指标列出最小值、中位数和最大值。
不足 1000 项时 P99.9 等于最大值。首项计到第一次 MoveNext 返回，
完成计到枚举终止及释放。单向上传耗时截至本地提交完成，服务端另核验已消费的总次数。
`RowsAsync` 和 `JoinAsync` 各输出 16 项，后者输入为 2 + 15 项。
`bytesPerOutput` 为整批客户端分配除以输出总数，包含请求、输入和终态的摊销。
分配按客户端进程全部线程的 GC 总分配差计量，包含输入构造、业务校验及 UTF-8 路径的 JSON 转换，
Emit 直接传 CLR 值。CPU 为客户端整批进程时间，RSS 为批末工作集。
