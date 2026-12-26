# Full performance matrix: plan, run isolated shards, validate completeness

This tool verifies full-matrix **structure, source/binary provenance and correctness**. Its output always says `performanceDecision: not-assessed`. Version equivalence, tail-latency regressions, allocation budgets, recorder perturbation and the #732/#931/#933 experiments retain their independent acceptance decisions.

## Plan without running workloads

Use a clean checkout of the final candidate, with this tool committed into it:

```bash
python3 eng/performance-matrix.py plan --platform linux \
  --output artifacts/full-matrix/plan.json
```

`--platform` is `linux`, `macos` or `windows` (default: current host). This executes the **existing** `run-performance-matrix.sh` in `SHARPLINK_MATRIX_PLAN_ONLY=1` mode. The shell enumerates the same loops/arguments but never calls dotnet, creates output directories or publishes/runs binaries. Stream `all` expansion and report/recorder version are read from their C# source; changed enum/argument shapes fail closed pending review.

Current Linux/macOS full plan: **135 shards, 2,835 reports, 19,170 cells, 133.125 hours of warmup + measurement**. Windows excludes UDS: 108 shards, 2,205 reports, 14,910 cells, 103.542 hours. Build, AOT compilation, process startup, drain and failures are additional. Each shard retains five repetitions, full payload/concurrency defaults and both pools except AnonymousPipe's single pool. Shards are transport × profile × runtime × workload; AOT has no oneway-backpressure shard. The longest timing-only shard is 129.17 minutes.

Plans contain every report filename, exact invocation arguments, `(operation, concurrency)` result cell, shard command and counts. Validation regenerates the plan from the runner and rejects shortened/edited plans. A single JSON file can contain many cells; counting files alone is insufficient.

## Run one shard on an otherwise idle, matching platform

```bash
python3 eng/performance-matrix.py run-shard \
  --plan artifacts/full-matrix/plan.json \
  --evidence artifacts/full-matrix/attempt-01 \
  --shard tcp-balanced-jit-unary
```

This command **does run real load**. Do not run it concurrently with other workloads on the same machine. It refuses a reused shard directory and requires clean, exact source and matching host platform. Inherited matrix overrides are removed; only the saved full plan supplies parameters. If a shard fails, retain its directory. Diagnose first; a justified new attempt uses a new root, never overwrites the old evidence.

The wrapper saves `runner.log` and `execution.json`, including actual exit status and source identity/cleanliness after execution. The shell's optional `SHARPLINK_MATRIX_PROVENANCE` hook captures `provenance.json` immediately after build/publish and before first execution of each runtime/project. It records actual SDK/runtime inventory, CPU, OS/architecture, input environment, original binary paths, and copies the executed entry binary (plus SharpLink DLLs for JIT) into `binaries/` with integrity identities. No identities are inferred from a report's assembly version. Do not hand-author sidecars for real runs.

The scheduler checks the candidate shell, capture script and build_layout.py against the tool checkout. Before copying a JIT assembly, capture checks its path against the Release TargetPath evaluated by MSBuild for the same project.

For NativeAOT, the binary identity and planned runtime kind are retained. The report's actual `.NET` runtime version must also appear in the captured installed toolchain inventory. If a cross-published/bundled runtime differs from that inventory, validation stops: inspect and arrange a matching toolchain before a new experiment rather than relabeling the old run. This is a supported-evidence constraint, not a performance conclusion.

Direct legacy invocations of `run-performance-matrix.sh` remain unchanged unless the optional planning/provenance variables are supplied. They do not gain an execution receipt automatically; use `run-shard` for this acceptance tool.

## Validate a shard, then the complete assembled attempt

```bash
python3 eng/performance-matrix.py validate \
  --plan artifacts/full-matrix/plan.json --evidence artifacts/full-matrix/attempt-01 \
  --shard tcp-balanced-jit-unary --output artifacts/full-matrix/shard-check.json

python3 eng/performance-matrix.py validate \
  --plan artifacts/full-matrix/plan.json --evidence artifacts/full-matrix/attempt-01 \
  --output artifacts/full-matrix/full-check.json
```

The first result is explicitly `scope: single-shard`. Only the second checks the complete platform matrix. Output report paths must be new and outside shard directories. Downloaded artifacts must retain this layout:

```text
attempt-01/
  tcp-balanced-jit-unary/
    execution.json
    provenance.json
    runner.log
    binaries/...
    jit-r1-tcp-balanced-p1-1-unary-0.json
    ...
  ... every other planned shard ...
```

Validation rejects missing/extra report files, missing/duplicate/extra result cells, truncated attempts, process failures, source mismatch, different parameters, wrong JIT/AOT binary type, missing environment metadata, modified archived binaries, sample loss, zero/invalid timing, missing/nonfinite percentiles and nonzero failures/cancellations. Its numerical correctness checks follow `PerformanceReportValidator` and additionally bind exact planned configuration/cells and provenance. It does not change the original recorder validator (27 matrix + 10 stream reports).

**Raw oneway-backpressure is not a failure waiver.** The report may expose saturation. Any nonzero `Failure` remains a failed correctness result under the existing strict validator semantics, even if coverage is complete. Keep the raw report and diagnose/classify the failures; this tool does not invent an allowed-error threshold or silently subtract them. OneWay measures local acceptance, not receiver business completion.

## Offline regression tests

```bash
python3 -m unittest discover -s eng/tests -p 'test_performance_matrix*.py' -v
```

Fixtures are labelled synthetic, are never performance evidence and run no benchmarks. They cover the production shell enumeration, platform totals, shard partition, missing/duplicate cells/reports, wrong source/runtime/configuration, incomplete execution, binary integrity, provenance and sample failure controls.

## Opt-in feature smoke

`feature-matrix.py` is a separate check from the full release matrix. Build the Release .NET 10 benchmarks first and pass a `--dotnet` host with .NET 10 when it is not the default runtime. Each mode takes a **new** output directory, and repeating `--feature-profile` selects only these cells:

```sh
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release -f net10.0
python3 eng/feature-matrix.py --mode allocation --output /tmp/sharplink-alloc-attempt \
  --feature-profile tcp-unary-plain --feature-profile tcp-unary-meter \
  --feature-profile tcp-named-stream-credit512 --feature-profile tcp-oneway-plain
python3 eng/feature-matrix.py --mode performance --output /tmp/sharplink-perf-attempt \
  --feature-profile tcp-unary-plain --feature-profile tcp-unary-meter \
  --feature-profile tcp-named-stream-credit512
```

Set `SHARPLINK_MATRIX_PLAN_ONLY=1` to list the exact cells without a build, run, or output files. `--profile balanced` selects the runtime tuning profile, not a feature combination. See `plan.json`, `summary.json`, and each cell's `raw.json` / `receipt.json`.

**OneWay allocation.** `tcp-oneway-plain` uses a separate .NET 10 JIT process per endpoint, one issuer, and one prepared loopback TCP Session. Each endpoint records whole-process Start / Logical / Drained bytes. Client logical means local queue acceptance without a deadline, not a flush or remote ACK. Server logical is observed after every distinct sequence has reached the end of the handler. Both sides then independently verify original-Session drain. The server preallocates a per-window sequence table before Start. No held handler or per-call timer from the functional check is part of this sample.

The raw report includes a separate warmup, then two zero-call controls and four RPC windows (128/512, then 512/128). Keep both orders: the client can build up multiple queued sends and exhibit pool growth. Report each side and window without subtracting control bytes or averaging away cold behavior.

**OneWay timed smoke.** Performance mode uses separate 4,096-call warmup and 32,768-call measurement windows, not the allocation windows. Run alongside Unary in a single selection (sequential cells, separate raw reports and receipts):

~~~sh
python eng/feature-matrix.py --mode performance --feature-profile tcp-unary-plain --feature-profile tcp-oneway-plain --output out/oneway-timed
~~~

The client times issue through the last local acceptance. The server starts just before acknowledging readiness to the issuer (including that IPC handoff) and stops in the last completed handler. Each rate uses its own process's monotonic elapsed ticks and frequency. They are different boundaries, not a cross-clock latency or a server ACK. CPU is process total through each side's own drain, in 100 ns ticks; zero observed ticks on a coarse clock do not mean zero cost. This is a short functional smoke, not steady throughput or release qualification. Ordinary LoadTest retains its original local-acceptance semantics.

The two Unary cells retain the original in-process accounting. The named cell uses a .NET 10 JIT client and server in **separate processes**, one prepared physical TCP Session, and two named inputs with 4B items and 512B negotiated credit. An untimed held-reader control proves two independent pending sized-credit directions, then completion on that Session. It does not claim each subsequent sample waited. Both ends check full connection credit return, original request/stream owners and send-pump drainage before recording the drained boundary.

- **Allocation:** each endpoint uses whole-process managed allocation counters and records the unadjusted Start/Logical/Drained window counts. The server's logical sampling follows notification that the client consumed all replies; it is not a server-side per-RPC timestamp. No-op control bytes are reported, never subtracted. Empty named streams estimate fixed B/flow. Equal numbers of flows with 128 and 1,024 items **per input** estimate the steady-item slope separately per endpoint, over the increase in **combined left and right items**. It does not identify a particular direction or treat a negative slope as zero.
- **Performance:** a separate run measures flows/s and items/s through client-local drain, side and combined CPU/flow, and caller-observed latency for the selected narrow workload. Server drain is verified independently, after the client wall timer stops; this is not a shared through-both wall interval. The short window is not performance qualification, AA/AB evidence, or support for other stream shapes, credit settings, runtimes, or transports.

The optional **tcp-named-stream-credit512-deadline** and
**tcp-named-stream-credit512-cancel** timing cells use a generated client-streaming
method with two named inputs and one integer reply (not duplex). The method opts in
to the configured timeout via a parameterless `[Timeout]`. The first cell selects 2 s;
the second disables the fallback and passes a real caller token instead. Successful
timed calls must enter with the selected control; the 128 successes do not include
the following untimed terminal probe.

Before timing, a separate call holds both input readers until two 512-byte credit
waits for that same request are visible. Require DeadlineExceeded on both ends or
caller-token cancellation with RemoteCancel on the server, verify physical drain,
then complete a second held call with 256 items per direction on the original
Session. To run just those two functional calls, invoke the benchmark executable
with `--rpc-feature-named-credit witness <one-of-the-two-IDs> <new-report.json>`.
An empty window list is expected in witness mode, not evidence for any timed cell.
In **allocation** mode the same two IDs instead measure blocked-to-drain
bytes per terminal, not success cost, bytes per item, or whole-flow allocation.
After both named inputs stall at 512 B of credit on the same request and the
server proves owner identity, each peer samples local allocation. Client logical
end is its observed deadline/cancellation result; server logical end is its
cooperative cancellation signal, not handler completion. Both sample again after
physical drain. These totals include in-window IPC, observers, exception and
drain work. Keep cold, warmup and four no-RPC controls separate; only six
terminal calls contribute to each side's bytes per terminal. Do not subtract
controls. The post-window 256-item-per-direction success must reuse the original
session. No timing samples are taken.

Named-credit IPC and RPC stages are bounded. Timeout or error kills and joins the peer; EOF releases the deliberate hold before server shutdown. Run the benchmark executable with `--rpc-feature-named-credit timeout-self-test` for the real child timeout-and-reap control.


For Unary controls, select `tcp-unary-typed`, `tcp-unary-typed-deadline`, `tcp-unary-retry-first` or `tcp-unary-retry-once` the same way. These four cells use a separate single-int fixture; do not compare their numbers to the older two-int Unary baseline as though only a flag changed.

- **Typed/deadline:** both closed int response hooks transform the response; a separate canary witnesses both hooks. The deadline cell uses an explicit 5s client fallback and the canary must see positive remaining time on both sides. Its otherwise identical typed-only control must see no deadline. The ordinary samples exercise the transforms without reading canary timing.
- **Retry:** both use built-in immediate Retry (max two attempts) on an explicitly idempotent method. An independent canary must send a real Unavailable server response and succeed through a second physical handler invocation. First-success windows have one attempt per logical call and no failure. Retry-once windows have one deliberate fixture exception and one success per logical call; reported cost includes creating and mapping that error, real TCP responses, and the retry. It is not an isolated framework retry-overhead estimate.
- Both modes preserve raw attempted/completed counts and check the original session drains. Allocation is the combined client/server GC process counter (not separate sides), with recorded, unsubtracted no-op control windows. Timing is a separate client wall sample with combined process CPU; reporting is smoke-only, not a performance gate.

Add `tcp-unary-admission-immediate` or `tcp-unary-admission-queued` to select the single global concurrency permit and bounded queue fixture. The immediate canary holds the actual permit with no queue. The queued canary and **every sampled pair** hold the permit with one RPC, observe both a charged follower and exactly one waiter in the original server's native global concurrency queue before the follower handler enters, then release and consume both replies. A queue pair is **two logical RPCs**; caller latency in this cell is the **follower** only. Coordination, polling, gate allocation and the holder remain included in the pair-window CPU/allocation/throughput. Do not treat the queued profile as a pure admission-overhead ratio against the c1 immediate profile.

For Admission + Retry, select `tcp-unary-admission-retry-deadline-first` and/or
`tcp-unary-admission-retry-deadline-recovered`. Each pair is one holder and a
queued idempotent follower (two logical RPCs). Observe one native waiter and
a positive byte charge before releasing the holder. The recovered case requires
one Unavailable followed by success on the same key. Each handler entry must
have a positive deadline: two entries per first-success pair or three per
recovered pair, **not** a count of transport writes or Retry decisions.

Outside the sampled windows, actually expire a queued follower by selecting
a 1-second client budget after its holder has captured 15 seconds; restore
the policy, cancel a different follower with its own token and recover with
a retried call. Each terminal follower must leave the queue without entering
the handler, with its holder still active. Require physical drain and reuse on
the original Session. Same-process totals include the holder, coordination and
the full retry path. Latency covers the follower only. The no-RPC controls are
reported without subtraction. Use either allocation or performance mode;
these are independent diagnostics, not a release verdict.

Choose `tcp-unary-zstd-below-threshold` or `tcp-unary-zstd-compressed` for the same 8,192-byte compressible echo on a single TCP Session with real Zstd negotiated. Only the request threshold changes (16,384 or 256 bytes) and responses remain raw. An untimed canary witnesses actual client compression and server decompression in the compressed cell and no provider calls below threshold; both must echo the exact bytes. This is an intentional below-threshold control, **not** a claim about fallback after attempting incompressible input. The canary counters are off in the measured windows; the forwarding provider wrapper and generated echo remain. These cells report same-process combined client/server allocations and CPU only, and do not qualify other codecs, providers or payloads.

The benchmark executable can also run `--rpc-feature-admission-compression timeout-self-test` to time out the fixture caller wait while the follower is genuinely queued (not the server queue deadline), release the held permit, and verify that both calls drain and the same Session serves the next RPC. This deliberately slow control is not a matrix sample.

### Call lifetime and metadata with request compression

Select these independent cases in one invocation (sequential execution, separate reports):

```sh
python eng/feature-matrix.py --mode performance --output out/call-meta \
  --feature-profile tcp-unary-call-di-async-dispose \
  --feature-profile tcp-unary-metadata-zstd-below-threshold \
  --feature-profile tcp-unary-metadata-zstd-compressed
```

In performance mode, the **Call DI** cell runs 64 warm-ups and 512
successful calls. A separate held call proves asynchronous service and scoped dependency
disposal in order. In the sampled window every handler suspends, each call owns distinct
instances, and both disposal paths must register and complete once per call. Latency and
combined in-process CPU stop at logical completion; physical drain and a successful
post-window RPC on the original Session are separate requirements. For a non-timed
functional check use the benchmark executable with
`--rpc-feature-call-lifetime witness tcp-unary-call-di-async-dispose <new-report.json>`.
Its four operations and null timing fields cannot qualify as a timed receipt.

In allocation mode the same Call DI ID uses a gate before sampling, 64 warm-ups
per arm and two opposite-order groups with empty controls and 64/256 calls per arm.
The **host** arm uses the server's own Call registration, scope factory, suspended
business handler and the single-consumer disposal helper
`DisposeForAwaitingCallAsync`. It bypasses transport and dispatch;
its logical boundary includes lease disposal. The **TCP** arm measures both sides in
one process through receipt of the reply, followed by full drain. It retains the
real dispatcher's choice of disposal path; a completion race may choose a different
path than the explicitly awaited local lease. Both arms include
their actual per-call service, scoped dependency, asynchronous disposal receipts,
coordination and counters. A final RPC proves original Session reuse.
Report raw Start/Logical/Drained counts and separate B/host-call and B/RPC.
Never subtract either control or label the result as framework-only overhead.

The **Metadata + Zstd** pair also supports `--mode allocation`. The original 8,192-byte
echo and request thresholds are unchanged. Three prepared proxies send empty, single (A)
and multiple (B) metadata on the same Session. The separate activation sequence is empty,
A, A, B, B, empty. Each RPC window repeats A, A, B, B; the receiver must see exactly half
single and half multiple. Every compressed request must hit the real encoder and decoder;
neither responses nor below-threshold requests may use them. Harness windows must have no
activity. Unlike the original Zstd pair, per-window counters stay enabled; the same-process
samples include those counters and are not an isolated metadata delta or a release gate.

### Matched idempotent Unary controls

~~~sh
python eng/feature-matrix.py --mode allocation --feature-profile tcp-unary-idempotent-off \
  --feature-profile tcp-unary-idempotent-deadline \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter --output out/matched-unary
~~~

These three cells use the same generated, non-cancellable, idempotent
`RetryAsync(int)` at c1 (one prepared TCP Session per cell). The first has all
four switches off. The second uses only a five-second request timeout: before
warmup, a separate handler is held until the caller sees `DeadlineExceeded`,
then released and drained. No interceptor is needed to prove this case.
The combined cell independently witnesses one Unavailable followed by success
(two actual attempts), both typed response transforms and positive remaining
deadlines on both sides before warmup. The Meter witness is armed after those
activation probes and before warmup. It verifies the exact prepared method
and per-side call events in every window, including zero events in controls.

After 512 warmup calls all sampled requests succeed on their first attempt.
Retain the two rounds of 128 and 512 calls and their no-RPC controls separately.
These are unadjusted client **plus** server process bytes, not per-side numbers
or an attribution of the combined delta to any single switch.

### Recovered Retry with Activity sampling

To keep the same generated method and Meter listener, use the existing
`tcp-unary-idempotent-retry-deadline-typed-meter-recovered` as the no-Activity
control. Append `-activity-none`, `-activity-propagation` or `-activity-all-data`
to select a real listener returning None, PropagationData or AllDataAndRecorded.
These IDs support both allocation and performance. Counts stay in one process;
the observer cost is included and there is no exporter.

Every logical success has one failed physical attempt and one success. Verify
N logical client, 2N attempt and 2N server sampling callbacks even with None,
which must start no spans. For the two active decisions, starts and stops match
sampling, both attempt and server errors total N each, and the attempts link
to the local logical caller. Identity tags are required only on full-data spans.
Empty harness windows must not emit events. This does not attest cross-wire
parentage, OTLP export, or release performance.

### Controlled success timing (smoke only)

~~~sh
SHARPLINK_MATRIX_PLAN_ONLY=1 python3 eng/feature-matrix.py --mode performance \
  --feature-profile tcp-unary-idempotent-off --feature-profile tcp-unary-idempotent-deadline \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter-recovered
~~~

For actual measurement, omit the plan-only variable and use a fresh output directory.
Each matched Unary cell times 1,024 successful logical calls. The recovered cell
requires 2,048 physical attempts, including 1,024 Unavailable results. Both combined
cells verify each key, both typed responses and actual Meter events in the measured
window. Timing and CPU end at logical completion; physical drain is checked separately.
CPU is a **combined process** measurement. Exhaustion stays allocation-only: no successful
calls exist for the latency denominator.

### Matched Unary across separate processes

~~~sh
SHARPLINK_MATRIX_PLAN_ONLY=1 python3 eng/feature-matrix.py --mode performance \
  --feature-profile tcp-unary-idempotent-off-split \
  --feature-profile tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split
~~~

Both profiles call the generated `RetryAsync(int)` over TCP at c1 in distinct
client and server processes. They do not reinterpret the existing process-total
samples. One successful request per key requires one server entry with all controls
off or two with immediate recovery (one Unavailable response, an active deadline,
typed responses and Meter). Check each key and actual server entries independently
of client retry decisions. Both ends must drain and reuse the original connection.

Client elapsed and response latencies end at logical completion. Server timing
uses the server's own frequency and includes physical drain. CPU ticks are 100 ns
process totals for the corresponding window; a zero reading means insufficient
resolution, not free execution. The CPU sum combines costs from those two distinct
windows per logical completion or per server attempt; it is unavailable if either
side returned zero ticks. No cross-process timestamp subtraction is valid.
The client reports nearest-rank P50/P95/P99/P99.9 over 1,024 logical calls after
512 warmups. This is a short smoke sample, not a stable tail or release verdict.

For an **untimed** adapter check, use the Release benchmark DLL with
`--rpc-feature-unary-split witness <profile> <new-json-path>` and either ID above.
It exercises four calls after two warmups. A witness cannot be replayed as a timed report.

#### Recovered split: server logging scope evidence (untimed)

Use the same Release .NET 10 benchmark DLL and recovered profile. Run each mode
once with a new output path. These are functional checks, **not** new matrix
profiles, allocation samples, working-set reports or timing inputs.

~~~sh
retry=tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split
dotnet "$dll" --rpc-feature-unary-split log-scope-off "$retry" "$out/scope-off.json"
dotnet "$dll" --rpc-feature-unary-split log-scope-on "$retry" "$out/scope-on.json"
~~~

Both modes install the same server logging provider. Two markers outside the
business window prove it is live even when scope capture is disabled. After two
warmups, require four successes, four failed first attempts and eight physical
server entries. With capture enabled, all eight request scopes must be distinct,
nested under the original session scope and disposed; with capture disabled
the request and session scope counts must be zero. No client scope is required.
Keep the original typed response, retry, Meter, drain and reuse checks. Verify
session scope disposal after server shutdown before writing count-only results.
The observer never formats application logs or exports identifiers or fingerprints.

#### Recovered split: OpenTelemetry SDK evidence (untimed)

Only the existing opt-in SDK build accepts this mode. Use its Release .NET 10 DLL.
The default build rejects the mode and requires no additional dependency.

~~~sh
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release -p:SharpLinkOtelEvidence=true
retry=tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split
dotnet "$dll" --rpc-feature-unary-split otel-evidence "$retry" "$out/sdk.json"
~~~

One SDK provider and a manual cumulative reader per process **replace** the
ordinary exclusive Meter observer. The checking exporter runs in process.
There is no periodic collection, OTLP receiver or network export. Allocations
and timing are not measured. Check three explicit collection/export pairs per endpoint:
after two warmups, four additional calls and original-session reuse. Provider
shutdown may perform another export; it is not a manual checkpoint.

Match side, contract and method, and classify duration counts by status.
The business deltas require four client completions, eight attempts and four
retries; the server must see four completions and four Unavailable failures.
An active sum of zero proves balance only, not the number of increments or
decrements. The proof records SDK versions and counts, never payloads or IDs.

### TCP ACK and single input (allocation only)

~~~sh
python eng/feature-matrix.py --mode allocation --feature-profile tcp-ack-plain \
  --feature-profile tcp-input-stream-credit512 --output out/ack-input
~~~

Both cells use a separate local server process and the original physical Session.
For ACK, the generated no-payload call remains pending with a request-table entry
while a separate remote handler is held. Only after release does the caller await
the TCP response and drain. The sampled windows count successfully awaited ACKs,
not local OneWay acceptance, and reconcile against unique received and completed IDs.

For one input, an isolated held reader proves one actual 512-byte credit waiter on
input 1 with four-byte items. After releasing it, verify 256 items in order. Each
round reports the empty-flow cost over 16 flows, then compares 128 and 1024 items
per flow (opposite order in round two). Divide the byte difference by
16 x (1024 - 128) items, not twice that. Keep client and server separate and
show empty controls without subtracting them. Neither cell is a timed verdict.

### Directional TCP stream allocations

~~~sh
python eng/feature-matrix.py --mode allocation --feature-profile tcp-output-stream-credit512 \
  --feature-profile tcp-duplex-stream-credit512 --feature-profile tcp-oneway-stream-credit512 \
  --output out/directional
~~~

Each profile uses the same isolated client/server process pair per cell, original
physical Session, 512-byte stream credit, ordered four-byte values and one serial
caller. A separate positive control verifies that the intended sender stalls on
wire credit, then completes 256 items per active direction. The gate is **not** in
sampled windows and cannot establish a per-window stall rate.

* Output: hold the consumer after the first value, check a real direction-0
  sized waiter on the server, then validate every remaining value and EOF.
* Duplex: the server is also holding its input reader. Match the pending upload
  on direction 1 with the blocked download on direction 0 by request ID before
  releasing either side; recheck the download before releasing the input gate.
  This is not a pair of named uploads.
* Input OneWay: record the actual direction-1 waiter type. The business handler
  confirms ordered input EOF, but cannot finish until the caller has returned.
  Client completed means **local** stream acceptance only; more than one remote
  handler can still be live. Each window verifies distinct sequence IDs, consumed
  inputs, business completions and physical drain, with no per-call IPC.

Each side reports raw control bytes and empty-flow bytes divided by 16 real calls.
The per-item slope uses the difference between 16 calls at 128 and at 1024 items
in one direction. In duplex keep the other at 128; report both slopes on each
side. Reverse the sample order in the second round. The process totals include
fixture costs, are not control-subtracted, and small negative slopes are noise.
These cells have no performance mode or release verdict.

### Local IPC Unary controls (allocation only)

~~~sh
python eng/feature-matrix.py --mode allocation --feature-profile sharedmemory-unary-plain \
  --feature-profile sharedmemory-unary-meter --feature-profile namedpipe-unary-plain \
  --feature-profile namedpipe-unary-meter --output out/local-ipc
# Linux or macOS only
python eng/feature-matrix.py --mode allocation --feature-profile uds-unary-plain \
  --feature-profile uds-unary-meter --output out/local-uds
~~~

These reuse the prepared M01 AddAsync(int, int) service and worker with one caller,
no deadline, and plain or push Meter enabled. Both peers must observe the selected
transport on the same prepared Session. Each attempt uses a unique local name or
socket path and existing default transport options. Windows reports UDS not-run.
Do not assume that TCP-only optimizations apply to these cells.

After warmup, record two rounds of 128 and 512 requests, each with a no-RPC
control and an injected-tail positive control. Report **whole process** bytes
(client plus server), not per-side allocations. A valid sample may be nonzero:
keep raw windows, strict-zero status, and runtime/OS labels. Do not compare
absolute numbers across different hosts. No performance or release verdict.

### Verify a frozen feature selection across batches

Before collecting any results, freeze the approved **IDs and mode**, not the union of reports.
Generate the expected plan with the existing entry point. For example (Bash, UTF-8, outside the checkout):

```bash
plan() { SHARPLINK_MATRIX_PLAN_ONLY=1 python3 eng/feature-matrix.py --mode allocation "$@"; }
plan --feature-profile tcp-oneway-plain --feature-profile tcp-ack-plain > "$out/expected.json"
plan --feature-profile tcp-oneway-plain > "$out/first.json"
plan --feature-profile tcp-ack-plain > "$out/second.json"
python3 eng/verify-feature-batches.py --expected "$out/expected.json" \
  --plan "$out/first.json" --plan "$out/second.json"
```

After the independent runs, use their original directories and the trusted full checkout SHA and
per-build lowercase DLL SHA-256 from outside the reports. No benchmark is launched by either check.

```bash
python3 eng/verify-feature-batches.py --expected "$out/expected.json" --commit "$frozen_sha" \
  --batch "$out/first" "$first_dll_sha256" --batch "$out/second" "$second_dll_sha256"
```

Run the verifier from the same revision with identical manifest bytes. Include UDS only for
Linux/macOS workers and verify such a combined selection on Linux/macOS. The approved IDs must be
executable in that mode. Keep unsupported cases and failed attempts in the release ledger, not as
successful receipts. Verify allocation and timing separately; neither mode implies the other.
Missing, repeated or unexpected IDs, mismatched plans, dirty or different checkouts, invalid
summaries, changed raw bytes or non-reproducible measurements fail. This checks smoke evidence
consistency, **not** build provenance, qualification, strict zero allocation or release readiness.

For **performance batches only**, add a read-only latency description after receipt replay:

```bash
python3 eng/verify-feature-batches.py --expected "$out/performance-plan.json" --commit "$frozen_sha" \
  --batch "$out/timed" "$timed_dll_sha256" --describe-latency
```

`latencyDescriptions` projects verified v1 performance samples into nearest-rank P50/P95/P99/P99.9
(`p999`) in microseconds. Plain/Meter, Unary controls (including Retry and Activity), Call DI,
immediate admission, Zstd/metadata and split Unary use one sample per logical RPC, not per attempt.
Split Unary uses the client clock only. Queued admission with or without Retry measures one follower
per pair, not the holder. These windows end at logical completion, before drain.

Dual named credit profiles time each successful flow, not each item or the separate cancellation
or deadline witness. Only their client window includes local drain. Drain duration is never inferred.
OneWay rates do not supply latency (`not-measured`). With 128 or 512 samples P99.9 is the maximum,
not stable tail evidence; unrecognized adapters are `unsupported`.
No files are rewritten and the result remains smoke-only.

### Static TCP runtime eligibility (separate smoke)

From the repository root on Windows x64 with the pinned SDK, both runtimes and NativeAOT build
prerequisites, choose one TFM and engine per invocation. Use a fresh output directory.

```powershell
$tfm = 'net10.0'  # or net11.0
$engine = 'jit'   # or nativeaot
$name = 'SharpLink.FeatureRuntimeSmoke'
$root = "$PWD/test/$name"
$project = "$root/$name.csproj"
$out = (New-Item -Type Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid()))).FullName
if ($engine -eq 'jit') {
    dotnet build $project -c Release -f $tfm -p:PublishAot=false
    $entry = "$root/bin/Release/$tfm/$name.dll"
} else {
    dotnet publish $project -c Release -f $tfm -r win-x64 -p:PublishAot=true
    $entry = "$root/bin/Release/$tfm/win-x64/publish/$name.exe"
}
if ($LASTEXITCODE) { throw 'Build failed' }
$sha = (Get-FileHash $entry -Algorithm SHA256).Hash
foreach ($mode in 'off','on') {
    $receipt = "$out/$tfm-$engine-$mode.json"
    if ($engine -eq 'jit') { dotnet $entry $tfm $engine $mode $sha $receipt }
    else { & $entry $tfm $engine $mode $sha $receipt }
    if ($LASTEXITCODE) { throw "Failed: $mode" }
    $receipt
}
```

Each process runs both endpoints, using the benchmark's non-cancellable `AddAsync` contract at c1.
Check the same generated IDs across reports and a stable client-observed session **within** each run.
One warm-up, four checks and one reuse hit the handler six times. Only `sharplink.calls.duration`
is selected: each side reports zero events when off or five when on, excluding warm-up. The digest
identifies the loaded JIT DLL (not the apphost) or the published NativeAOT EXE.
Normal shutdown does not prove physical owner drain. This is not a feature batch, cross-runtime
pair, allocation or performance qualification.

### Split Unary working-set replay (instrumented, separate from timing)

Run only the existing off and recovered profiles, once each, on the same approved .NET 10 JIT
build. Use a fresh output directory and an independently recorded SHA-256 of the benchmark DLL.

```bash
off=tcp-unary-idempotent-off-split
retry=tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split
dotnet "$dll" --rpc-feature-unary-split resource "$off" "$out/off.json"
dotnet "$dll" --rpc-feature-unary-split resource "$retry" "$out/retry.json"
python3 -B eng/replay-split-resources.py --dll-sha256 "$dll_sha256" \
  --report "$off" "$out/off.json" --report "$retry" "$out/retry.json"
```

The external observer samples both endpoints after warmup (512) for 1,024 logical calls.
Only full pairs within the client's logical window count. The 10 ms wait is not a guarantee:
inspect read spans and gaps. Fewer than two pairs is INCONCLUSIVE. Each process's sampled peak
is a lower bound. The largest sequential pair sum may double-count shared pages and is not a
simultaneous peak. Baseline, post-drain and settled (at least 250 ms later) are separate readings,
not managed heap or leak evidence. CPU and latency remain null; use the normal performance pass.

Replay checks the external entry DLL pin and endpoint identity continuity including loaded
app-local managed closure hashes. It does not authenticate the observer, process ancestry,
closure contents or source commit. Retain raw hashes with the external same-commit campaign plan
and build evidence; neither descriptive values nor a successful replay constitute qualification.
