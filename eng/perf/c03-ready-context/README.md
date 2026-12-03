# C03 ready-handler owner: explicit context and new long-window qualification

Keep the old ready-handler experiment (head 55ac9a832e5cdcb136f6672f7dcced9525ace7bb,
[run 47120477776](https://github.com/SunSi12138/SharpLink/actions/runs/47120477776)) immutable.
Its unit suite failed one registration-flag assertion (2391/2392), integration passed 752/752,
and the pending A/A allocation span was 10.168579 B/RPC (>8), before any candidate measurement.
The full integration run also reported an unobserved "accept failed" exception; the exact
same stack was already present in [fused-owner integration](https://github.com/SunSi12138/SharpLink/actions/runs/47103122246/job/144241745889),
so this is a known preexisting warning, not evidence of a new response-owner defect.
Do not suppress that warning or change the accept loop in this experiment.

## Correctness contract

Correctness is externally observable behavior, not equality of the implementation or
ValueTaskSourceOnCompletedFlags. An async wrapper may own the context and register its source
with different flags. The .NET 10 ConfiguredValueTaskAwaiter.OnCompleted forwards
FlowExecutionContext; the compiler builder may capture context on its own state machine
and use unsafe registration. The failed source flag alone cannot distinguish those paths.

This candidate explicitly captures the eligible request's ExecutionContext before transferring
ownership, then registers the original unconsumed invocation without a scheduler or implicit
context flow. Resume within the captured context and restore the producer's context on exit,
including inline callback and completion-before-registration. Clear the context reference
before invoking the callback; do not touch the owner after it may publish to the pool.
If flow is suppressed or a distinct pushed call context exists, keep the old fused path.
Do not reimplement terminal arbitration, writer ownership, cancellation, response/error
mapping or send backpressure. Existing helper still owns those. It starts after the invocation
is ready, eliminating its common handler-wait suspension, not all possible send suspensions.

The tests isolate Activity-Off vs a real server Activity observer, verify whether the source
registered before or after ready handoff, verify exactly one source consumption, original
request scope and AsyncLocal value, producer restoration, no scheduler capture, Activity
completion, and all original owners released. Test completion before registration, inline
and asynchronous producer callbacks, and suppressed-flow fallback. Keep success, errors,
deadline, backpressure, and previous generation tests enabled. No requirement for an exact
registration flags value. In a trace wrapper case the actual original source's flags are
diagnostics only; no claim that the previous failure was proven to come from that wrapper.

## Independent performance protocol, frozen before running

A = previous fused owner 7aa4a5953a2c476c97d236092cc5d162bb132de8 (not the failed ready candidate).
B = explicit-context ready owner. Old dev-vs-fused synchronous A/A failures stay unresolved.
A and B use identical measured code and fixture; only widen the M01 parser per-worker
maximum from 8192 to 32768 in both arms. 32768 and 131072 ops/worker, two repeats at each,
8 workers, fresh process each arm, 2,097,152 successful RPCs across the two predetermined
large windows. Four times the previous longest window size; does not drop windows or
change thresholds. A/A first, then AB then BA; first failure stops. Same >24 B/RPC pending
saving, <=8 B/RPC A/A spread, <=3% timing bands, <=8 B/RPC sync increase. Only run the sync
guard if the pending candidate passes. Not equivalent to a stable dedicated-host guard
against dev. Keep all raw receipts including failures and log hashes/topology.

Separate marked EventPipe trace A/B, in independent processes, uses the previously validated
reader and pinned tools. The diagnostic trace is not part of untraced timing and may still
run if A/A is inconclusive, but only after unit correctness passes. Report source-type ticks
and unresolved categories, never exact allocated bytes per sampled stack. Same benchmark
fixture and parser bound, original 8192 trace window size.

Production candidate and test/benchmark inputs are frozen at a4cba777d05845a0bbbad26339106cfad0f9684c
for the diagnostic job. No new production probe counters. No generated ABI, API, wire or
allocation budget change; no automatic merge. Dev has advanced to 5c93d56, with only
test/docs/workflow changes since 48c621b6; retain the pinned historical fused production
candidate for causal comparison and do a fresh current-dev qualification before merging.
