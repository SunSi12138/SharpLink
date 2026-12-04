# C03 idle pump wake rendezvous

Frozen parent: merged #1068 dev 1b9d9fe838ba38bae776023f658f135186ef8c93.
Diagnostic evidence: https://github.com/SunSi12138/SharpLink/actions/runs/47263597468
and https://github.com/SunSi12138/SharpLink/actions/runs/47267920708.

The actual WakeupSignal calibration reproduced 0 B for early registration
and exactly 32 B for every late and crossing registration. Pending c8 had
3375 allocating scopes; sync c8 had 884 in a separate scoped run. Those counts
are diagnostic, not uninstrumented production rates. This candidate targets
only the idle send-pump registration; do not optimize the call-state pool,
measurement mode, or other remaining sites in this PR.

The idle pump is a single-consumer configured unsafe await. It now uses a
retained IValueTaskSource<bool>/IThreadPoolWorkItem with one atomic completion
phase. Registration publishes callback/state before its CAS; the completion
winner exchanges the phase, and exactly one side queues the actual work item
on the global queue. Synchronous observation of completion needs no subsequent
producer field access. Execute clears references before invoking the callback,
which may immediately rearm the source. The claimed arm token selects the
source; latch/deadline ownership remains in the original generation word.
One extra retained object per WakeupSignal is the explicit startup/residency
tradeoff. Ordinary and timed waits keep the original Core implementation
and context/scheduler semantics; the specialized internal idle path rejects
non-None flags. No public API or benchmark workload changes.

Tests cover actual early, late, and completion-after-status-observation
registration with warmed exact per-thread allocation counts, globally queued
callbacks, latched and timed transitions, concurrent producer mailbox bursts,
and latch crossing. Existing WakeupSignal tests remain unchanged.

## Frozen paired qualification

Pending c8 and sync c8 run independently on the same host within each profile:
AA1, AA2, AB-A, AB-B, BA-B, BA-A, fresh processes; four repetitions, 32768 and
131072 operations per worker, warmup 32768 per worker. Identical original M01
workload and control order, raw process-wide allocation, physical/binding drain,
original strict-zero predicate and timing witness. Dedicated host is required
for release qualification; hosted comparisons are directional only.

Sub-byte allocation target needs its own preregistered noise limits:
A/A long-window spread <= 0.040 B/RPC pending or <= 0.012 B/RPC sync;
A/A QPS and CPU ratios within 3%. Each AB and BA mean allocation saving must
exceed both 0.001 B/RPC and the absolute A/A mean difference. Each candidate
QPS >= 97% baseline, CPU/RPC <= 103%. Run all arms even if A/A is inconclusive,
preserve every raw receipt and return a nonzero decision on any failed gate.
Do not change previous experiment gates, retry to erase failures, or infer
strict zero from a passing comparison. Whole-process residuals may dominate
this small site saving; an inconclusive comparison must remain inconclusive.
No auto-merge.
