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
