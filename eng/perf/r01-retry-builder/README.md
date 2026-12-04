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
