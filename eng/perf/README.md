# Deterministic allocation gate

5.0 仅以 v3.3.0 为性能对照。见[同机工作量、原始样本与复核规则](v5/README.md)。

Issue #251 adds a hard managed-allocation regression gate for a small set of steady-state hot paths. The gate is intentionally not a throughput benchmark: it measures process-wide managed allocation with `GC.GetTotalAllocatedBytes(precise: true)` after warmup and enforces checked-in absolute budgets.

## Covered cases

- `rpc-add-sharedmemory-c1`: tiny unary RPC, one in-flight worker.
- `rpc-add-sharedmemory-c8`: the same RPC with eight concurrent workers on the steady-state client/session path.
- `rpc-oneway-sharedmemory-c1`: end-to-end string-payload OneWay path (`PublishEventAsync(int, long, string)`, includes server-side string decode), with the receiver's current asynchronous read pending before each send.
- `rpc-oneway-numeric-sharedmemory-c1`: pure-numeric OneWay transport/runtime path (`PublishNumericEventAsync(int, long)`, no payload string decode), with the receiver's current asynchronous read pending before each send.
- `rpc-add-namedpipe-c1`: tiny unary RPC over NamedPipe, one in-flight worker.
- `send-pump-idle-wake-balanced`: enqueue -> idle send-pump wake -> force-flush -> drain cycle.

Every case uses at least five independent samples. A sample is normalized only when every requested operation completes successfully. The gate checks both the median B/op and the min/max spread; missing/malformed budgets, runtime-major mismatch, unstable samples, empty filters, non-Release builds, and operation failures all fail closed. JSON is written on both pass and failure.

The OneWay receiver and ordinary send-pump idle/wake preconditions are bounded to five seconds and remain inside the measured operation. An empty setup flush starts the lazy send pump outside measurement. These constraints select the intended waiting path without changing workloads or allocation budgets; see [measurement boundaries and failure diagnostics](../../doc/allocation-gate.md).

## Running locally or in CI

```bash
dotnet restore test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release --no-restore
./eng/run-allocation-gate.sh
```

Harness self-tests can be run with:

```bash
dotnet run --project test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj \
  -c Release --no-build -- \
  --allocation-gate-self-test \
  --output artifacts/perf/allocation-gate-self-test.json
```

The server call-admission benchmark also has a fast smoke test that initializes its real TCP-backed
benchmark environment, acquires and releases one call slot, and cleans up without running the full
BenchmarkDotNet measurement suite. CI runs this after building the benchmark project:

```bash
dotnet run --project test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj \
  -c Release --no-build -- --server-call-admission-smoke-test
```

On the #999 study branch, real RPC benchmark setup calls `PrepareAsync` before the timed work.
Endpoint-selection cases prepare the full Ready set after their configured readiness gate.
`LocalProxyCreationBenchmarks` measures only `CreateProxy` on disconnected clients: static and
collectible registrations are set up before timing, and neither case connects or binds. The historical
`ProxyCacheBenchmarks.RepeatedGet_*` measured cache retrieval on the old API; those rows are not
an A/B baseline for the new creation benchmark. Measure cold Prepare separately if needed.

Run the same negative control as CI:

```bash
bash ./eng/run-allocation-negative-control.sh
```

It injects 2,048 B per `rpc-add-sharedmemory-c1` operation. This exceeds the checked-in
budget even if the uninstrumented path allocates zero bytes. The script succeeds only when the
harness exits with its failure status and a fresh, single-case report shows a median over the
checked-in budget with a complete, stable sample set. A crash or inconclusive measurement does not
prove the gate rejected the injection.

## Budget maintenance

`allocation-budgets.json` is an explicit contract, not a rolling baseline. Do not automatically rewrite it from CI output. A budget change must be reviewed like a production performance change and should include the gate JSON from the old and new code plus the reason the new ceiling is acceptable.

Use Linux Release builds and the repository-pinned SDK. Warmup, operation counts, concurrency and case definitions live in `AllocationGateRunner`; the JSON contains only the policy thresholds and sample count so a threshold change is obvious in review.

When the repository moves to a new .NET runtime major, the gate deliberately fails because `runtimeMajor` no longer matches. Re-run all cases on the new runtime, inspect at least five repeated CI executions, update the checked-in budgets in a dedicated PR, and retain before/after artifacts in the PR discussion. A runtime migration must not silently inherit the previous runtime's allocation budget.

Throughput and latency remain soft evidence in the existing performance workflows. They are not coupled to these deterministic allocation thresholds.

## Exact-head RPC allocation evidence

The separate [M01 evidence runner](../../doc/rpc-allocation-baseline.md) records generated TCP
Unary logical and drain windows, original Session identity, unmodified raw process counters,
and a delayed positive control. It never updates or replaces the regression budgets above.

## 功能组合：首批可执行 smoke

[`feature-profiles.json`](feature-profiles.json) 是实际组合定义，引用[配置合同 F01–F10](../../doc/configuration-contract-ledger.md)，不是每个配置族都已经有负载。运行器只展开明确选中的组合；`--feature-profile` 可重复，`--profile` 仅表示性能调优，首批只支持 Balanced。原性能矩阵和 Allocation Gate 的选项、结果与门槛不变。

```bash
# 单选、批量都可以仅输出计划（stdout），不构建、不运行、不新建输出目录。
SHARPLINK_MATRIX_PLAN_ONLY=1 python3 eng/feature-matrix.py --mode allocation \
  --feature-profile tcp-unary-plain
SHARPLINK_MATRIX_PLAN_ONLY=1 python3 eng/feature-matrix.py --mode performance \
  --feature-profile tcp-unary-plain --feature-profile tcp-unary-meter

# 由仓库锁定的 SDK 构建，实际运行需要 .NET 10 JIT。
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release -f net10.0
python3 eng/feature-matrix.py --mode allocation --output artifacts/perf/feature-alloc-01 \
  --feature-profile tcp-unary-plain --feature-profile tcp-unary-meter
python3 eng/feature-matrix.py --mode performance --output artifacts/perf/feature-perf-01 \
  --feature-profile tcp-unary-plain --feature-profile tcp-unary-meter
```

两者复用同一已准备的生成 Unary、TCP loopback（双端同进程）、单连接、并发 1、无请求期限。只改变 SharpLink Meter 的订阅。正例要求成功调用在 client/server 各发出一个匹配的 `sharplink.calls.duration`：`rpc.side`、生成合约/方法 ID 和 `rpc.sharplink.status=Ok` 均校验，同时校验 started/completed/active、尝试次数和排空；plain 无启用的 SharpLink Meter/Activity。此 Meter 见证没有 exporter/轮询，其回调参与量测，不能外推到 OTel 或所有生产订阅器。

分配独立调用 M01，保存进程总字节、真实完成数、逻辑及物理排空边界、夹具与注入对照；不报告伪客户端/服务端分配。性能窗口不读取分配计数，独立保存总 CPU/墙钟和每 RPC tick，供计算 QPS 与各分位；`elapsedTicks` 和 `latencyTicks` 用原始报告的 `frequency` 换算，`cpuTicks` 是 TimeSpan tick（100 ns），不能用 Stopwatch 频率换算。物理排空在计时窗口之后单独验。没有 A/A、AB/BA 或通过性能门的结论。每个新的 attempt 目录保存共用清单的 hash 和选中计划，为每个组合单独保存原始输出与日志；缺文件、未命中或不同配置均不得通过。摘要中的 `checkoutCommit` 和 `benchmarkDllSha256` 只记录运行侧来源，不能独立证明 DLL 来源。双具名输入 `tcp-named-stream-credit512` 已支持分配和独立性能冒烟，不代表双工或发布资格。

这是 [3.0 #1194](https://github.com/SunSi12138/SharpLink/issues/1194) 的窄 smoke，不是冻结候选的完整配置或发布资格。发布矩阵的组合、精确候选、平台及正式阈值仍须独立验收。

### 生产负载与传输对照

在 [Performance Matrix Smoke](../../.github/workflows/performance-evidence.yml) 手动选择以下模式。留空 `source_sha`，工作流使用所选引用的实际提交。每次可运行 1 至 5 轮。原始报告与运行环境随工作流产物上传。

| mode | 工作负载 | 统计范围 |
| --- | --- | --- |
| `tcp-mixed` | [单连接和四连接混跑](../../test/SharpLink.Benchmarks/RpcTcpMixed.md)，并发 16、32、64 | 每一轮覆盖 18 组，每组预热 2 秒、测量 10 秒。按 Unary 和流分别统计。 |
| `tls13` | TLS 1.3 和双向认证，在并发 1、8、16、32、64 下比较 Balanced 与 LowLatency | 计时进程测量延迟、吞吐、CPU 与进程托管分配。独立诊断进程记录发送批次和 SslStream 写入次数。系统调用、TLS 记录和网络包需要单独跟踪。 |
| `tls13-bulk` | 同样的认证和运行配置，在并发 1、16 下发送 4、16、64 KiB 的 `Memory<byte>`，返回 `Int32` | 每个进程预热 4,096 次、测量 8,192 次。两种配置的批量请求客户端发送队列上限均为 8 MiB，可容纳 64 个 64 KiB 请求及帧头。分别校验载荷长度、首尾标记、服务调用数和双向明文字节量。 |
| `quic` | [独立 QUIC 实验](../../experiments/SharpLink.Transport.Quic.Tests/README.md)与 TCP + TLS 1.3 | 先在 .NET 10 和 11 上检查互操作和断连隔离。然后在相同延迟和丢包配置下，分别比较单会话和三会话的混跑 P99。建议使用偶数轮交替执行顺序。 |

为 `tls13` 或 `tls13-bulk` 指定 `source_sha` 时，工作流会交替两个版本的执行顺序，核对每组的请求及响应明文总字节数。基线只允许 v3.3.0 的固定提交，且两边的探针须支持相同工作负载。`tls13` 配对可选 2 至 5 轮，`tls13-bulk` 配对可选 2 或 4 轮。单独测一个尺寸可在 `eng/run-tls13-matrix.py` 命令上加 `--payload-kib 16`，每个尺寸使用独立输出目录。

TLS 计时进程在预热和分配采样数组后开始统计，到本轮 RPC 逻辑完成为止。每调用分配量包含客户端、服务端、运行时和测试任务的托管分配，不含握手、结束后的排空检查与原生内存。

QUIC 的 `quic-1` 目录记录两端各一条物理连接的对照。`quic-3` 目录记录同一条 QUIC 连接上的三条双向流与三条独立 TCP 连接的对照。每条双向流承载一个 SharpLink 会话。两组的物理连接数和拥塞控制范围不同，结果请分开解释。

托管机的可用处理器数见 `cpu.txt`。并发数表示同时工作的调用方数量。比较版本时请固定机器、运行时、会话数量、连接准备状态和负载。默认 `smoke` 与 `allocation` 无需安装 QUIC 依赖。

### Linux 全量分配复测

手动运行 [Performance Matrix Smoke](../../.github/workflows/performance-evidence.yml) 时，默认 `smoke` 沿用原矩阵。
选择 `allocation` 并保留 `repetitions=1`，可按受测提交的清单顺序运行 Linux 支持的全部分配组合。
`source_sha` 留空测量所选分支或标签的工作流提交。单版分配任务只测当前工作流提交。
该版本须具备功能矩阵及批次校验器。可在干净的 Linux 工作树根目录完成上面的 Release 构建后复现：

```bash
python3 -B eng/run-feature-allocations.py --commit "$(git rev-parse HEAD)" --output artifacts/perf/alloc-all-01
```

`catalog.json` 保留全部组合及跳过原因，`expected.json` 在运行前锁定可执行组合。
`build.json` 和作业日志在测试开始前记录受测提交和基准 DLL 的 SHA-256，供下载后独立校验。
`batch/` 保存计划、摘要、原始报告、日志及逐项回执。仅当全部通过且按提交 SHA 与运行前 DLL 哈希重放成功时才写入 `verified.json`。

### Typed Unary 分侧分配（仅 allocation）

同一个 Release net10.0 构建，一次选择多格，按格顺序启动两个独立进程：

~~~sh
python3 eng/feature-matrix.py --mode allocation --output artifacts/perf/typed-01 \
  --feature-profile tcp-typed-success-000 --feature-profile tcp-typed-success-110 \
  --feature-profile tcp-typed-success-001 --feature-profile tcp-typed-success-111 \
  --feature-profile tcp-typed-success-101 --feature-profile tcp-typed-success-011 \
  --feature-profile tcp-typed-timeout --feature-profile tcp-typed-cancellable-success \
  --feature-profile tcp-typed-cancel
~~~

- 成功六格固定原 `TypedAsync(int)`、TCP loopback、c1 和同步业务。三位依次为客户端响应拦截（×3）、服务端响应拦截（+17）、5 秒请求期限。核真实返回值和两端次数；pending 指调用端返回时尚未完成，并非业务必定挂起。无拦截的 001 在计量窗后另扣一次真实请求，须在 5 秒请求期限触发 DeadlineExceeded 后才释放，物理回执恰消费一次并复用原会话；工具超时不算通过。
- 成功格若只有部分调用在首次读取 `IsCompleted` 前已完成，且返回值、双端计数、分配边界和排空检查全部通过，保留该次计数到 `runner.log`。每个配置至多重测一个完整窗口，使用同一会话、新的请求键和相同调用数。最终每个有效窗口仍须满足 `pending == attempts == calls`。到期和取消格不重测。
- 双端拦截的真实到期格用原方法、1 秒期限。显式取消和对应成功格使用另一个 `TypedAsync(int, CancellationToken)` 合约、双端拦截、无期限。注册和取消仍计入业务窗；不能将两种签名之差归给取消。
- 以上到期、可取消成功、显式取消三格的 v2 原始报告在每个窗口（含预热、空对照及注入）单列 `callerSource.count` 和 `callerSource.allocatedBytes`。只在客户端同线程同步测量构造：带令牌的两格每窗新建一个 CTS，真实到期格不建，记录 0 个、0 B。它不是每次调用的成本，不除以 RPC 数、不与两端业务字节相加或相减。激活与复用探针不在其内。旧 v1 回放不含该字段，表示未测，不满足这三格的新证据要求。
- 成功格先预热 512，然后按 0/128/512/0/512/128 记录每侧原始字节；终态先预热一次，按 0/1/0/1 记录，每窗独立。空窗不扣除，两端另注入已知尾部。每个终态必须见证远端物理等待已注册；调用方确认 DeadlineExceeded 或相同令牌的取消后才释放源，核物理消费恰一次。最终同 Session 再次成功。
- 每端分别记录起点、逻辑点、物理排空点。客户端逻辑点为调用完成或观察到错误，服务端为业务进入计数达标（终态为获知调用方已观察错误、尚未释放物理源）；两侧总量相加，不相减时钟。终态含异常与配合控制开销，按 B/终态报告，不并入成功 B/RPC。结果不是严格零或性能资格。

### Retry 三种结果（耗尽仅 allocation）

[首成和重试成功的独立计时](../performance-matrix-acceptance.md#controlled-success-timing-smoke-only)不替代以下分配窗。

~~~sh
python3 eng/feature-matrix.py --mode allocation --output artifacts/perf/retry-01 \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter-recovered \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter-exhausted
~~~

这三格固定同一个幂等 `RetryAsync(int)`、net10.0 JIT、TCP loopback、单连接 c1、5 秒正期限、双端 Typed 响应钩和真实 Meter。最多尝试两次，不退避。窗外激活调用均首败次成；**窗内**分别为首成、首个 Unavailable 后成功、连续两个 Unavailable 后停止。每个逻辑请求使用唯一递增正整数，服务端按进入顺序检查每键 1/2/2 次；client.attempts 和 client.retries 只佐证策略，不能替代实际到达。

原始报告中 logicalCompleted 只计成功，retryOutcome.logicalTerminals 包含成功与耗尽。每 N 个请求，服务端分别收到 N/2N/2N 次，Unavailable 次数为 0/N/2N；客户端最终失败数为 0/0/N。两端响应钩各执行 N/N/0 次。Meter 的 duration 只计 Ok，unavailableDuration 和 failedUnavailable 分列异常，零值可省略。四个业务窗与四个空对照均检查原会话物理排空；每窗收据分别用排空原始字节除以逻辑终态数和实际物理尝试数，空对照不扣减。两端同进程总量（含异常处理和 Meter），不是分侧值或正式性能结论。

### Admission 排队已满（仅 allocation）

~~~sh
python3 eng/feature-matrix.py --mode allocation --output artifacts/perf/queue-full-01 \
  --feature-profile tcp-unary-admission-queue-full
~~~

TCP loopback、.NET 10 JIT、双端同进程；固定一条已持有许可的请求和一条已占满队列的请求，逐个发出额外请求。每个拒绝必须同时满足 ResourceExhausted、AdmissionQueue 和 queue/queue_count；同样的详情码但 queue_bytes 不计入。前后均须在原会话看到 1 个许可、1 个排队项、正且不变的排队字节数、1 个原生等待者、2 个挂起调用。拒绝窗内业务入口增量为零。

先预热 8 次拒绝，再以 16/64/64/16 次运行，配相同占位的空对照。B/拒绝只用占位就绪到最后一次拒绝后仍保持占位时的字节增量除以实际拒绝数。另列建立占位、释放两次调用并排空、原会话成功恢复一次并排空的成本。空对照不扣减，不测吞吐或延迟。

## TCP 新连接到首次 Unary（Linux，按需运行）

在 [Performance Matrix Smoke](../../.github/workflows/performance-evidence.yml) 选择 `tcp-first-call`，保持 `repetitions=1` 和空白的 `source_sha`。工作流自动对比 3.3.0 标签与所选引用，每档执行 24 轮配对。

也可以在受信任的 Linux 主机上用普通用户运行。需要本地 Git 对象、仓库指定的 SDK、.NET 10 运行时、Python 3、tar、util-linux、iproute2、内核 netem 支持，以及可通过 `sudo -n` 创建网络命名空间的权限。CI 使用完整历史和标签，仅选用已审查的源码引用，任务成功后上传新生成的 JSON。

~~~sh
python3 eng/perf/tcp-first-call/run.py --baseline v3.3.0 --candidate HEAD \
  --rounds 24 --output artifacts/performance/tcp-first-call/results.json
~~~

基线的标签、版本和提交必须同时匹配。候选只允许 5.0。工具核对版本和 `LoadTestService.cs` 的一致性，在临时源码副本中为原有 LoadTest 增加计时入口，分别构建 Release net10.0。未提交的产品改动不会进入构建。结果只覆盖 .NET 10 JIT 下的 TCP 新连接，不能外推至进程启动、.NET 11、NativeAOT 或稳态吞吐。

每档单独创建匿名网络命名空间，只启用其中的 `lo`，依次使用无整形、每向 10 ms、每向 20 ms。往返额外延迟约为 0、20、40 ms。提权范围仅含网络隔离和配置，随后放弃权限再启动采集器和 .NET 进程。每档超时 300 秒，最后一个进程退出后内核回收该命名空间及队列。配置失败时直接退出。每档另记录 5 次 TCP 建连耗时，便于核对延迟是否生效。

每个版本常驻一个进程，内含该版本服务端和客户端。每次采样新建单连接客户端，从 `ConnectAsync` 开始计时，包括创建代理，直到首次 `ILoadTestService.AddAsync` 返回。结果核对、客户端释放、进程间通信和服务端启动均在窗外。任一返回值错误或调用失败都中止采集。

| 路径 | 绑定方式 |
| --- | --- |
| `prepare` | 3.3.0 显式调用 `PrepareAsync` |
| `declared` | 5.0 Node 建连后显式调用 `PrepareAsync` |
| `undeclared` | 5.0 Node 首次调用时按需绑定 |

每档先预热 6 轮，再按三条路径的全部 6 种排列循环。正式轮数须为 6 的倍数，范围 6 到 120。每轮的顺序和三次原始毫秒数保存在 `profiles[].rounds`。报告同时给出各路径中位数，以及先逐轮相减再取中位数的 `median_paired_difference_ms`。例如 `prepare_minus_declared` 为正表示5.0 显式绑定路径耗时更短，可与该档实测 TCP 建连耗时对照。该测量没有预设加速通过线，重复运行需选新的输出文件。
