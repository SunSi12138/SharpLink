# R01 — private retry loop builder reuse

Tracks #1071 R01 / #1001 C07. Frozen actual dev `1b9d9fe838ba38bae776023f658f135186ef8c93`.
**Experiment; not adoption evidence.** No local .NET SDK in the editing environment.
The earlier #1046 first-success 344.022 B/RPC and sampled retry state-machine box
are historical evidence only. This candidate preserves the single original retry
algorithm; only its private builder selection and direct internal result
consumption handoff change. A collectible compiler state-machine closure or
result uses the ordinary builder. Non-collectible closures use the stock
pooling builder. This is an experiment in forwarding public builder APIs, not
a new public async abstraction. It adds an inactive builder field and a mode
test; object size, CPU and cache retention require measurement.

The direct path must consume the internal retry result even when it completes
before the logical observer is installed. Telemetry and interceptor terminals
already await that result. Public late result consumption, logical/attempt
release, exception/cancellation, captured retry generation, backoff and
admission semantics remain guards. The added test cases live in an existing
retry regression to preserve discovery count. The generic builder probe checks
actual pending source-backed versus Task-backed selection for a collectible
request closure; it does **not** establish real dynamic-module/ALC unload
qualification. Actual collectible generated RPC, closed-type retention,
Debug/JIT/AOT and latency review are still required before adoption.

## Frozen evidence

Both arms use identical temporary overlays of M01, no shipping benchmark
changes. Exact prepared generated TCP integers, 30 s, c8, two long windows
of 1,048,576 successful RPCs per arm (plus the existing short/control
windows), 32,768 warmup per worker. Retry uses [Idempotent], [NonCancellable],
fixed endpoint, stock built-in retry. The handler count must equal successful
RPCs; Meter-on validates exactly one attempt and complete call measurements.
Measure both sync and truly pending service handlers. The off/on Meter modes
are separate fresh-process comparisons; idempotent retry-disabled and
ordinary non-idempotent controls guard other paths. These independent hosted
jobs are not a controlled cross-job feature-cost subtraction.

For each mode: A/A, then AB and BA; preserve all raw windows and stop on the
first failing gate. Retry modes: A/A spread <= 8 B/RPC and each AB/BA saving
>24 B/RPC for both handlers. Guard modes: A/A spread <=0.25 B/RPC and increase
<=0.05 B/RPC. All modes: A/A timing +/-3%, QPS >=97%, CPU <=103%.
No changes to original gates, fixture control predicate or raw-zero criterion.
Hosted receipts are directional. Independent EventPipe collects marked
allocation stacks; no tick count to exact byte conversion and no zero claim
from absent samples. Reader retains raw types/stacks and rejects missing
stacks/loss. No allocation, throughput or strict-zero conclusion before
actual receipts. Full review, c1 and broader matrix remain outstanding.

`python3 eng/perf/r01-retry-builder/run_paired.py --baseline 1b9d9fe838ba38bae776023f658f135186ef8c93 --mode retry --meter off --review-host hosted --output /tmp/r01-paired`

Do not merge merely because the experiment exists. Do not alter dev or close
#1071/#1001 before evidence and maintainer review.


## R1 immutable results (240b4bb5, old dev 1b9d9fe8)

[Run 47275165891](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891): 2401 unit + 773 integration passed; official PR Fast, API, Trim/AOT, package and other PR checks passed. Ordinary and idempotent retry-disabled guards passed both handler shapes.

- [Retry enabled, Meter Off A/A](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891/job/144849243837): 344.056984 / 344.054008 B/RPC, CPU 29.654207 / 30.703746 us (+3.54% >3%). INCONCLUSIVE_AA; no candidate timing windows.
- [Retry enabled, Meter On](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891/job/144849243834): AB 536.048653 -> 192.047359 B/RPC, QPS +4.29%; BA 536.036491 -> 192.050522 B/RPC, QPS -4.16%. STOP_BA; no sync-timed comparison. No adoption. Both directions save ~344 B/RPC. The BA QPS failure stands; the remaining 192 B are not yet proved to be one allocation site.
- [Original trace artifact](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891/artifacts/15812642898), manually inspected A/B summary, ticks and trace-receipt JSON: 655360 measured RPCs each, 30/30 markers, zero lost events, zero missing RPC stacks. A 2189 RPC ticks (2188 retry loop AsyncStateMachineBox, 1 GCMemoryInfoData); B zero RPC ticks, three warmup ticks. Raw traced-window totals A 225478344 B / B 33752 B (344.052 / 0.05150 B/RPC). NOT_QUALIFYING_TRACE, not performance or strict-zero evidence. B returned exit 2 solely because the old reader required nonzero measured RPC ticks; original failure receipt retained. Generic harness-stack category was misleading for the allocated retry box type.
- Guard artifacts: [plain](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891/artifacts/15813791013) / [idempotent-off](https://github.com/SunSi12138/SharpLink/actions/runs/47275165891/artifacts/15813905890).

## R2: existing pooled metrics-only observer + exact current dev

Base `06c83d9e34a377cb9bf6572cdf484b1c036fba44` includes #1070. Start from actual merged dev plus original R1 increment, then R2; two-parent commit, no force push. All original retry-loop, conditional-builder and direct handoff code remains unchanged. The additional production change only extends the *existing* pooled observer eligibility to prepared response-bearing idempotent calls with captured retry enabled, non-collectible result type and no actual logical Activity. Traced/interceptor/retry-disabled/unprepared observer paths remain as before. Same observer awaits once and completes the same scope before separate logical release; no owner fusion (#1055) or skipping observer on listener detach. Hypothesis: remove remaining Meter-only observer box and CPU overhead; requires actual measurements. Extend existing regression without changing test count: declined Activity sampling, success/immediate retry/failure/cancellation, balanced metrics and caller AsyncLocal restoration.

Private experiment trace reader now distinguishes zero sampled RPC events from missing/invalid data. Zero-sampled receipt requires complete marker sequence, no loss or missing RPC stacks, valid exact receipt, and stackful warmup evidence in the same trace. Label DIAGNOSTIC_VALID_NO_RPC_TICKS; this is not a zero-byte certificate. Baseline must observe the known retry box. Classify known retry/observer types first, retain raw frames, print summary even on failure. Separate Meter Off and On traces; no changes to historic C03 readers or exact raw-byte predicate.

Fresh current-dev R2 A/A, AB, BA use original thresholds, windows and warmup. Add retry-disabled Meter-on guard, retain original guard profiles. R1 failures remain immutable, no repeat to erase failure. Old command/base above refers to R1; R2 command:
`python3 eng/perf/r01-retry-builder/run_paired.py --baseline 06c83d9e34a377cb9bf6572cdf484b1c036fba44 --mode retry --meter on --review-host hosted --output /tmp/r02-paired`
All R2 results pending; no performance/strict-zero claim. Actual ALC unload, retention, tail latency and independent review remain open. Do not merge.

## R2 immutable review results (1e845e3e, dev 06c83d9e)

[Review 6184451596](https://github.com/SunSi12138/SharpLink/pull/1072#pullrequestreview-6184451596) and
[run 47277578763](https://github.com/SunSi12138/SharpLink/actions/runs/47277578763):
2405 unit + 773 integration passed; nine ordinary workflows passed. No confirmed
P0/P1 code defect. Meter Off pending A/A QPS 52307.60 -> 50064.48 (-4.288%),
CPU/RPC -2.685%, allocation 344.030117 / 344.030949 B/RPC: INCONCLUSIVE_AA.
No candidate AB/BA or sync windows; this is baseline repeatability failure, not
a candidate regression. Meter On pending AB 536.023281 -> 0.028885 B/RPC,
QPS +3.15%, CPU -4.69%; BA 536.017906 -> 0.024967, QPS +1.31%, CPU -2.34%.
Sync AB 536.015217 -> 0.006950, QPS +4.34%, CPU -1.32%; BA
536.004192 -> 0.018505, QPS +2.34%, CPU -3.48%. Guards passed.
All strict-zero receipts FAIL. Off trace 2189 baseline retry-box ticks -> zero
candidate retry-box ticks (one cancellation-state tick); On trace 3221 retry-box
+ 145 observer ticks -> zero candidate RPC ticks, with stackful warmup.
655360 RPC/arm, 30 markers, zero loss/missing measured stacks. Diagnostic only.
These are review-reported results, not a new independent raw artifact inspection.
R1 and R2 failures remain immutable.

## R2 follow-up: qualification-only changes

No change to the four product files, retry generation, builder, observer, M01
overlays, test discovery census, or numerical gates. Extend the existing
collectible TCP regression with test-only idempotent generated methods for a
collectible request / ordinary int result and a collectible request / collectible
response. Each uses prepared generated proxies, forced pending responses, a
first-attempt Unavailable followed by success, and a subsequent first-attempt
success. Exercise direct, Meter-only, real Activity, client-intercepted, and
Meter + interceptor paths in separate collectible contexts. Check physical
attempts, terminal consumption, observer/interceptor witnesses, unregister/drain,
and weak-reference collection while the client/server remain alive, without
clearing pools. The new test is unqualified until the exact-head integration
suite passes; no unload claim from source alone.

### Independent dedicated-host preregistration (not executed)

Before any measurements, record a new immutable run ID, exact candidate commit
(parent R2 1e845e3ed2058865f17b90cf026584c66fb543d3 with identical product
files), frozen baseline 06c83d9e34a377cb9bf6572cdf484b1c036fba44, runner
identity, SDK/runtime, OS, physical cores and CPU quota, governor/power policy,
exclusive reservation and background load. Commit or otherwise publish this
registration before launching the first A/A; do not select the host based on
benchmark results. Use an exclusive Linux host with at least four distinct
physical cores, no other jobs/SMT sibling load, fixed power policy and no
concurrent measurements. Keep a clean detached checkout. No automatic repeat
after A/A failure, no changed thresholds or cross-job subtraction. A new
run must be independently preregistered, retain all old receipts and explain
what changed before data are collected.

Use the existing driver with --review-host dedicated. Fixed order at c8:
retry/off, retry/on, idempotent-off/off, idempotent-off/on, plain/off. Run each
once, sequentially, in its own new directory, preserving all exit codes, raw
receipts and logs, including failed or incomplete runs. Repeat the same fixed
matrix at c1 as a separate predeclared guard; never replace c8 with c1.

```bash
# Set to the published registration's new empty artifact directory (outside git).
: "${R01_RECEIPT_ROOT:?set to preregistered absolute output root}"
: "${R01_CANDIDATE:?set to preregistered full candidate SHA}"
test "$(git rev-parse HEAD)" = "$R01_CANDIDATE" || exit 2
test -z "$(git status --porcelain)" || exit 2
git diff --quiet 1e845e3ed2058865f17b90cf026584c66fb543d3 HEAD -- src || exit 2
mkdir "$R01_RECEIPT_ROOT" || exit 2
for concurrency in 8 1; do
  for pair in retry:off retry:on idempotent-off:off idempotent-off:on plain:off; do
    mode="${pair%:*}"; meter="${pair#*:}"
    name="c${concurrency}-${mode}-${meter}"
    rc=0
    python3 eng/perf/r01-retry-builder/run_paired.py \
      --baseline 06c83d9e34a377cb9bf6572cdf484b1c036fba44 \
      --review-host dedicated --concurrency "$concurrency" \
      --mode "$mode" --meter "$meter" --output "$R01_RECEIPT_ROOT/$name" \
      >"$R01_RECEIPT_ROOT/$name.log" 2>&1 || rc=$?
    printf '%s %s\n' "$name" "$rc" >>"$R01_RECEIPT_ROOT/exit-codes.txt"
  done
done
```

Original gates apply independently to every profile: A/A timing +/-3%,
retry allocation spread <=8 B/RPC, >24 B/RPC saved in each AB/BA, guard spread
<=0.25 B/RPC, increase <=0.05 B/RPC, candidate QPS >=97%, CPU <=103%.
Driver stops the affected profile sequence on failure; continuation to a
different preregistered matrix cell is not a retry or a waiver. Hosted push
receipts remain directional and cannot substitute for this run.

### Retained heap and tail diagnostics still required

On the same preregistered host, use independent fresh processes and equal
A/A, AB, BA workloads (never instrument the qualifying allocation windows).
At c1/c8, both Meter modes and sync/pending, record bounded per-worker
monotonic latency samples (count, p50/p95/p99/p99.9/max; identical sample
schedule), exact completed/attempt counts, error/drain witnesses, and full
GC/heap snapshots after startup, warmup, fixed sustained RPC volume, physical
drain, and two full collections. Keep workers alive during post-drain snapshots
so thread-static cache costs are visible. Compare retained retry state-machine
box count/shallow size and dominators/roots (thread-local cache versus shared
pool, collectible type roots), aggregate managed live bytes, committed GC heap,
RSS and GC pauses; retain raw snapshots and quantify cache cost per active
worker/type separately from transient allocations. Include a many-closed-type
soak, repeatable idle observation, and real collectible generated RPC tests.
Record the tail/retention acceptance criteria with the maintainer before
collection, not after seeing data. Report inconclusive or regressed cells
explicitly. No measurement, tail gate, SDK/AOT qualification or zero-byte claim
is implied by the follow-up. Keep draft and do not merge.

## R2 follow-up immutable results (dad45a1, dev 06c83d9e)

[Run 47282837308](https://github.com/SunSi12138/SharpLink/actions/runs/47282837308):
all nine regular PR workflows passed, 2405 unit + 773 integration passed
with the expanded real generated collectible RPC regression (same census).
Retry Meter Off and On both passed pending/sync A/A, AB and BA. Completed
job logs (B/RPC; candidate QPS and CPU change):

| Profile | Direction | A -> B | QPS | CPU |
|---|---|---:|---:|---:|
| [Off pending](https://github.com/SunSi12138/SharpLink/actions/runs/47282837308/job/144874448047) | AB | 344.038345 -> 0.038441 | +2.46% | -1.62% |
| Off pending | BA | 344.024834 -> 0.023415 | +1.21% | -0.68% |
| Off sync | AB | 344.003536 -> 0.005455 | +2.67% | -0.30% |
| Off sync | BA | 344.003971 -> 0.005173 | +4.87% | -2.29% |
| [On pending](https://github.com/SunSi12138/SharpLink/actions/runs/47282837308/job/144874448088) | AB | 536.023445 -> 0.026283 | +1.37% | -1.30% |
| On pending | BA | 536.025600 -> 0.022816 | +1.39% | -3.45% |
| On sync | AB | 536.003410 -> 0.019024 | +2.05% | +0.63% |
| On sync | BA | 536.004631 -> 0.006710 | +2.09% | -1.57% |

Plain Off and idempotent-disabled On guards passed. **New failure:
[idempotent-disabled Off pending AB](https://github.com/SunSi12138/SharpLink/actions/runs/47282837308/job/144874447961)
STOP_AB**. A/A CPU +1.33%, QPS -0.73%; AB 0.038570 -> 0.030888 B/RPC,
QPS 157017.44 -> 154625.95 (-1.52%), CPU 20.324065 -> 21.232963 us (+4.47%).
No BA or sync in that job. Keep failure; neither waive nor attribute to
host noise without evidence. All strict-zero receipts FAIL. Off trace
2190 baseline retry-loop ticks -> zero candidate retry-loop ticks + one
cancellation-state tick; On baseline 3193 retry-loop + 172 observer ticks
+ one harness tick -> one candidate Lock tick. Both valid 655360 RPC/arm,
30 markers, no loss or missing measured stacks. Job-log observations,
not independent ZIP inspection. Hosted directional evidence only.

### Guard attribution and benchmark dependency correction

The disabled path returns before the new retry builder, but executes the
extra RetryGeneration.Enabled condition in the direct invocation entry;
JIT/code layout/inlining effects are possible. One failed AB cannot
identify the cause. No product change justified yet. Also dad45a1 changed
DynamicContracts/DynamicServices, which are transitive benchmark build
inputs, even though M01 does not use their dynamic RPCs. The prior
direct-file identity check did not cover them. Preserve all receipts but
use the **original R2 product commit 1e845e3ed2058865f17b90cf026584c66fb543d3**
for the next independently preregistered product comparison, identical src
to dad45a1, with unchanged benchmark dependency sources. Run the existing
dedicated paired command at that detached commit and record the distinction
from the integration-test head. Do not pool data or change thresholds.

### Executable independent diagnostics (not M01 qualification)

`diagnostics/run_diagnostics.py` compares frozen dev to original R2 and
requires the current checkout to contain identical product src. It validates
transitive benchmark inputs and overlays both detached worktrees identically.
No shipping or original M01 measurement source is changed. Full diagnostic
runs use A/A, AB, BA fixed order, two equal 131072 RPC/worker windows after
32768 warmup/worker. Tail samples every 16th logical call, preallocated per
worker, preserves raw monotonic ticks and nearest-rank p50/p95/p99/p99.9/max
per window. Heap uses separate processes, snapshots at startup, warmup,
after each window, after two full GCs and fixed idle, keeping both peers
and workers alive. Full heap mode requires externally installed pinned
dotnet-dump and captures startup/post-GC dumps, raw SOS heap/type statistics,
and deterministic first-eight instance gcroot samples; not complete
dominator analysis. JIT mode separately captures InvokeUnary disassembly;
no timing conclusions from instrumentation. Meter-on checks exact attempt
and terminal receipts; Meter-off has completion, handler and drain witnesses
but no independent attempt metric.

Examples, new output directories on preregistered host:

```bash
python3 eng/perf/r01-retry-builder/diagnostics/run_diagnostics.py --kind tail --mode retry --meter off --profile pending-timed --concurrency 8 --output /tmp/r01-tail-off-pending-c8
python3 eng/perf/r01-retry-builder/diagnostics/run_diagnostics.py --kind heap --mode retry --meter on --profile pending-timed --concurrency 8 --dump-tool /absolute/path/dotnet-dump --output /tmp/r01-heap-on-pending-c8
python3 eng/perf/r01-retry-builder/diagnostics/run_diagnostics.py --kind jit --mode idempotent-off --meter off --profile pending-timed --concurrency 8 --output /tmp/r01-jit-disabled
```

Repeat the preregistered tail/heap matrix for c1/c8, both shapes and Meter
modes, never select favorable runs. Many-closed-type soak and full dominator
analysis still open. Hosted diagnostic smoke uses small A/B workloads,
numeric snapshots only (no heap dump); cannot resolve guard failure or
establish tail/retention acceptance. Diagnostic-only changes trigger
separate smoke, not repeated hosted qualification; workflow-only edits
to original experiment require explicit dispatch. Keep draft; no change
to product code or numerical gates.

### Diagnostic smoke correction (e634e28 historical failure)

[Run 47286027486](https://github.com/SunSi12138/SharpLink/actions/runs/47286027486)
failed in all four smoke cells before compilation or RPC execution:
the diagnostic overlay expected a single-line allocation-gate condition
but both frozen Program.cs files use a multiline condition.
No latency, heap or JIT result was produced. Keep the failed run and
artifacts. Anchor the new diagnostic dispatch to the unique Main
declaration instead; retain strict edit_once checking. Add an executable
preflight that reads the exact frozen Git blobs, applies the real
diagnostic overlay in retry, idempotent-off and plain modes, checks the
expected file set, command insertion, contract/policy selection and
identical A/B hashes, plus a quantile self-test. The preflight is not a
build or measurement; independent smoke must still compile and run.
No product or M01 qualification change. Do not rerun the original hosted
qualification just to replace its failed receipt.

## R3 candidate: direct dispatch and retry kickoff code layout

The [R2 diagnostic smoke](https://github.com/SunSi12138/SharpLink/actions/runs/47289004013)
at d1c5984 passed all four cells and all three actual-source overlay preflights.
These are instrumented smoke, not qualification: c8 pending 32768 completed
RPCs/window, 2048 latency samples/window. P99 in both measured windows:
Off 163.755 -> 156.674 and 150.074 -> 139.533 us; On 136.616 -> 130.146
and 131.810 -> 128.189 us. On window 0 P99.9 242.551 -> 287.194 us
(+18.4%); do not generalize short-window tails. Disabled JIT smoke CPU/RPC
33.094971 -> 34.087280 and 32.931488 -> 34.403534 us, +3.00% and +4.47%.
Instrumentation, host and order effects are not isolated; this supports
investigating the direct disabled route, not a causal performance conclusion.

R3 product-only commit [da52f519](https://github.com/SunSi12138/SharpLink/commit/da52f519f49b8a8688fc42b7232aff9752622b69)
is based on original R2 1e845e3e; its only increment changes Invokers, Retry
and an existing unit regression. The retry loop body and builder, attempt,
deadline, generation, telemetry observer and dynamic module semantics are
unchanged. Share the existing selection rule in GetEnabledUnaryRetryGeneration.
Direct calls now select the generation once in a dedicated dispatcher and
complete the ordinary one-attempt result with the original completion logic.
Enabled retry always consumes the internal pooled result via its own helper,
including completed-before-handoff; collectible result uses ordinary await.
The common invocation entry no longer repeats the retry generation/prepared
predicate after dispatch. NoInlining explicitly keeps the direct dispatcher,
retry-only handoff and compiler-generated retry kickoff separate. The extra
enabled-retry call and possibly different disabled-path JIT/copy cost are
trade-offs to measure, not presumed improvements. Existing generation test
adds disabled->enabled->disabled while calls are in flight, asserts exact
terminal ownership, and preserves the test discovery census.

The PR head merges this product-only commit with existing ALC tests and
diagnostics; do not force-push. Qualification workflow correctness runs
on the PR head. Paired and trace jobs verify identical product src and
unchanged benchmark/transitive inputs against frozen dev, then run the
original R2 experiment scripts from the detached product-only commit.
Independent smoke uses the same pinned R3 candidate, not the ALC-modified
integration checkout. This is a new product hypothesis with unchanged
original A/A, AB, BA gates and strict-zero predicates; historical R1/R2
failures remain. Compare actual fresh paired Retry Off/On and guards,
inspect JIT output for both dispatchers/entry and exact byte sizes;
avoid cross-job CPU subtraction or inferring a gain solely from JIT code
size. No qualification result until exact candidate CI and review. Full
dedicated-host preregistration must now explicitly name R3 product-only
SHA and separate PR correctness SHA; full tail/retention, dump roots and
many-closed-type soak remain outstanding. Keep draft.

## R3 immutable results and R4 candidate

[Run 47290390953](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953)
(PR head 7e4f350, product-only da52f519, frozen dev 06c83d9e):
2405 unit and 773 integration passed, including collectible generated RPC
and runtime generation transitions. The enabled Retry Off and On modes
passed A/A, AB and BA in both handler shapes:

| Profile | Direction | A -> B B/RPC | QPS | CPU |
|---|---|---:|---:|---:|
| [Off pending](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899291938) | AB | 344.027351 -> 0.023289 | +1.49% | -0.56% |
| Off pending | BA | 344.047382 -> 0.033371 | +2.64% | -3.28% |
| Off sync | AB | 344.004387 -> 0.005939 | +0.32% | -1.61% |
| Off sync | BA | 344.005257 -> 0.005173 | +2.52% | -1.13% |
| [On pending](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899292062) | AB | 536.023163 -> 0.024990 | +2.09% | -2.69% |
| On pending | BA | 536.029114 -> 0.035988 | +3.36% | -2.94% |
| On sync | AB | 536.004356 -> 0.007469 | +2.08% | -2.60% |
| On sync | BA | 536.003738 -> 0.006504 | +1.75% | -2.23% |

R3 rejected for adoption, with all failures retained:
- [Idempotent-disabled Off](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899291905):
  pending A/A passes; AB CPU 21.708597 -> 22.379511 us (+3.09%),
  QPS -0.92%, 0.027500 -> 0.036690 B/RPC. STOP_AB, no BA or sync.
- [Plain Off](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899291926):
  pending A/A and AB pass; BA QPS -3.07%, CPU -0.92%;
  0.032681 -> 0.019424 B/RPC. STOP_BA, no sync. The bare fast-path
  source was unchanged; no causal attribution to the candidate or host.
- [Idempotent-disabled On](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899292011):
  pending A/A QPS -4.63%, CPU -3.07%; INCONCLUSIVE_AA. No candidate
  performance window; baseline repeatability failure, not regression.

All measured strict-zero receipts FAIL. [Off trace](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899292029):
2191 baseline retry-loop ticks -> zero candidate retry-loop ticks and
one logical-invocation state machine tick. [On trace](https://github.com/SunSi12138/SharpLink/actions/runs/47290390953/job/144899291949):
3263 baseline retry-loop + 98 observer + one logical state machine tick
-> one candidate byte-array tick. Both 655360 RPC/arm, complete 30 markers,
zero lost or missing measured stacks. Job-log evidence, not independent
ZIP inspection or exact-zero evidence.

[R3 JIT smoke](https://github.com/SunSi12138/SharpLink/actions/runs/47290390919/job/144897106214)
passed diagnostically but disabled CPU/RPC increased +9.63% and +8.70%
in the two short, instrumented windows. R3's extra shared call boundary
and by-value control copies are hypotheses, not proven causes. Keep
short-window, instrumented and paired results separate.

### R4 product-only candidate 8f5d4aaf8c48e94b071b7a6b857cafefc7512bed

Remove R3's non-inlined direct optional-retry dispatcher. In the existing
common invocation entry, use one shared small selector (in descriptor,
in frozen control) for direct and observed/intercepted selection. A
captured disabled generation returns null before site inspection; for
a missing generation preserve the previous fallback capture only when
idempotent and prepared. The direct disabled/unprepared path invokes the
original one-attempt core and the original CompleteLogicalInvocation;
the existing non-idempotent bare fast path is unchanged. Only the
enabled-retry handoff and retry kickoff retain R3's NoInlining. Pass
request/control/descriptor by readonly reference to the retry-only
handoff, then copy into the same async loop as before. No async algorithm,
observer, builder, deadline, generation, ownership or public API changes
intended. AggressiveInlining on the small selector is an experimental
hint; its JIT/code-size and CPU effects require measurements, not assumed
benefits. Existing generation regression also defers a disabled public
result across a subsequent enabled call and checks distinct response
values and logical/physical drain without increasing test count.

Qualification uses the separately pinned R4 product-only SHA with exact
PR src equality and identical benchmark/transitive build inputs. Original
gates, stop rules and frozen dev unchanged. Expand JIT capture filter to
*Unary* to include direct handoff and selector names, and add an enabled
Retry JIT smoke cell; instrumented timing is not qualification. Keep
R1/R2/R3 records and retain every R4 failure. Full dedicated-host and
tail/heap qualification remain open. Do not merge.


### R5 product-only candidate 9d36a043

Product `9d36a0433591a71e236c64e509b6f94e8fe22da8` adds one prepared idempotent Unary case to the existing one-attempt completion path. The captured retry generation must be disabled and the invocation must have no telemetry, client interceptor, or endpoint admission policy. Its pending operation owns logical completion through the existing terminal path. The generation regression exercises cancellation and drain alongside policy transitions and deferred consumption, with the same discovery census.

Local Release verification passed 37 focused unit cases and two collectible generated RPC integration cases. The R4 local receipts, CPU failures and A/A results are retained. The frozen Dev, benchmark inputs, thresholds and A/A → AB → BA stopping order apply to the new candidate. R5 performance qualification is pending.

### R5 requalification on Dev bd38fe25

Dev `bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077` includes #1073's server cancellation-state pool change.
The product-only revision `62180a231df9b200c89cfef7d658baa5cc869efb` carries the same R5 client changes on
that Dev. This PR head adds the integration coverage and uses the same `src`
tree as the product-only revision. The existing experiment scripts pin both
revisions and check benchmark input identity. Earlier receipts stay attached
to their original commits.

The local TCP run separates Client and Server across CCDs and runs c8 and c1
serially. The c8 Retry Meter On sync-timed profile uses two 2,097,152-RPC long
windows per arm, following the preregistered R5 retest. Other local profiles,
hosted profiles, collection controls and acceptance thresholds keep their
existing settings. This update starts a new qualification run.
