# Stacked C03 experiment: persistent compiler worker for queued continuations

Exact parent [#1066](https://github.com/SunSi12138/SharpLink/pull/1066) at 127802583e70c0ed44dba53de54f3f3f30838d2f.
[Run 47142968826](https://github.com/SunSi12138/SharpLink/actions/runs/47142968826) passed:
64.784063 -> 32.333364 B/RPC, -50.09%; QPS +1.46%, CPU/RPC -1.02%;
sync QPS -1.58%, CPU/RPC +0.18% within the gate. 3456/3456 correctness cases.
All 201 measured allocation ticks in B were QueueUserWorkItemCallbackDefaultContext<System.Object>;
previous permit ticks 200 -> 0. Sampled count is not precise object frequency.
Strict zero still failed. Do not change the handler workload or subtract queue allocations.

## Hypothesis

The ordinary public configured ValueTask awaiter registers an Action<object?> plus delegate
state. In the real M01 handler's RunContinuationsAsynchronously ManualResetValueTaskSourceCore
path this causes a CLR thread-pool queue wrapper, whereas the runtime can recognize the
compiler state-machine-box callback. Do not reference private CLR types or use reflection,
UnsafeAccessor, private field layout or runtime patches in product.

Replace the generated private owner callback with one long-lived compiler async Task worker
per rented owner. On a cold miss, use the public IThreadPoolWorkItem API to start once on a
clean unflowed context. Warm renters directly wake its already registered private
IValueTaskSource signal. The actual compiler await on the original ValueTask<TResult> is
unchanged, preserving the runtime opportunity for state-machine-aware scheduling. Capture
the request ExecutionContext as before, explicitly restore it before actual handler await,
serialize/validate exactly once, then restore the neutral context before the worker parks.
Only after output publication has exited and the worker has registered its next wait,
and the consumer has exited GetResult, can the owner return to the existing bounded 64
slots per closed stub/result type. The private wake source snapshots its delegate and
state before invoking, since the worker may re-park inline. No reuse while publication
is still on the stack. A dropped owner and parked worker form an unreachable cycle;
no background thread per owner or permanent external registration.

Keep original synchronous success, concrete codec, Task, streaming, collectible and
suppressed-flow fallbacks. A cold worker may observe an already-completed source rather
than register; this is a valid completion race, not loss of suspension evidence. Explicit
registration barriers in actual emitted-helper tests retain the intended forced-pending
schedules, and new tests exercise completion before worker startup and collection of
request context, codec, writer and source references after parking. Actual M01 handler
still cannot complete before registration and proves all requested handler suspensions.
No public API/ABI/wire or allocation budget change.

Risks: extra parked Task box and wake object per retained owner, cold startup delay,
runtime context changes, signal concurrency and hot-path CPU. The solution may not
remove the queue wrapper on all runtimes or may cost more CPU than it saves. Require
exactly the existing fixed A/A -> AB -> BA protocol against the parent, >24 B/RPC savings
per pending pair, QPS >=97%, CPU <=103%, sync allocation increase <=8 B/RPC, same raw-zero
predicate and no repeated trials. Separate marked EventPipe trace classifies queued
work items and persistent worker frames. Correctness must pass before timing/trace.
Do not infer exact 0GC from a low result or missing sampled stack. If timing or correctness
fails, reject or isolate a new hypothesis; do not merge this draft.

Parent #1064 review follow-up is independent, not part of this experimental comparison.
Reconcile the stack after review; no automatic merge.


## R2: direct rearm of a neutral-context state machine (independent hypothesis)

R1 at 09e3589a0b43356f2b3c62240305f252bd1b1b2e [47153168328](https://github.com/SunSi12138/SharpLink/actions/runs/47153168328)
was **STOP_AB**: 32.288738 -> 0.620548 B/RPC, QPS -3.021236%, CPU/RPC +3.378495%.
A/A and all 3458 correctness tests passed, but both timing thresholds failed, so no BA
or sync candidate receipt exists. Trace 198 -> 4 queued work-item ticks, total 201 -> 5.
[Raw failure](https://github.com/SunSi12138/SharpLink/actions/runs/47153168328/artifacts/15749399999)
and [trace](https://github.com/SunSi12138/SharpLink/actions/runs/47153168328/artifacts/15749692789)
remain immutable; no rounding, waiver or repeat of the old candidate.

R2 changes only the generated private owner mechanism. R1 needed two state-machine
advances per RPC (wake and handler completion), a separate wake source, additional
synchronization, and request/neutral context restores. Try removing the park/wake
await entirely. A stable reference-type IAsyncStateMachine directly re-arms the
actual configured ValueTask awaiter using public AsyncTaskMethodBuilder.Start and
AwaitUnsafeOnCompleted. One box may remain live for the owner's lifetime, not one
logical Task per RPC; its Task is never exposed to callers. The public builder may
recognize the actual awaiter and use its optimized scheduling path. This is an
experiment in explicit builder usage, not a guarantee of the CLR implementation.
No private CLR APIs, reflection, UnsafeAccessor or private field assumptions in product.

Capture the neutral context once per eligible closed owner type on an unflowed
ThreadPool callback. Only when the current captured context is the exact neutral
snapshot may the long-lived builder register. Reference identity is just a conservative
optimization hint: missing or differing context uses the earlier #1065 cached
delegate path, with explicit context restoration and no request context captured
by the long-lived builder. The builder Start boundary restores synchronous caller
ambient changes; neutral completion relies on normal builder context restoration.
Non-neutral requests may retain the 32 B queue-wrapper cost rather than risk
capturing a request in a long-lived runtime object. Suppressed-flow, already completed,
collectible and ineligible shapes keep existing fallbacks. No global thread-local
request cache or per-request background thread.

The rental is not published to its consumer before registration returns. The
completion callback clears all request fields before signaling output; return
requires original publication and consumer exits. The completed callback does
no further owner work after the return boundary. The private builder is neither
reset nor completed on ordinary reuse and always carries neutral context. If the
bounded 64-slot pool cannot retain the owner, end the private builder lifetime.
This avoids retaining excess live builder tasks under async diagnostics. Runtime
version, debugger behavior, NativeAOT and resident/latency cost remain review risks;
no shipping acceptance based solely on this experiment.

Tests retain all original forced-pending, completion race, error, context, and
weak-reference assertions. A unique closed long result pool on an unflowed thread
explicitly observes the initialized neutral snapshot and armed generated builder.
It verifies same owner/builder/registration state on successive neutral calls,
interleaves non-neutral context, checks that request objects can be collected,
exercises asynchronous and registration-race completion, and forces one neutral
publication to remain active while 96 other owners are rented and consumed.
No assertion that arbitrary CLR continuation flags must equal previous flags.
Only generated owner fields are reflected for tests, not CLR private fields.

Compare R2 to exactly the same validated #1066 parent
127802583e70c0ed44dba53de54f3f3f30838d2f using the **unchanged** paired script, input
fixture, thresholds, runtime configuration, windows and first-stop rule. Separate
allocation-stack diagnostics categorize persistent frames and queue wrappers.
The original R1 evidence does not qualify R2. Correctness must pass before either
experiment. Non-neutral workload costs and retention are separate review obligations.


## Reconciliation after #1066 merge

Historical R2 [47157189660](https://github.com/SunSi12138/SharpLink/actions/runs/47157189660)
is frozen at 127802583e70c0ed44dba53de54f3f3f30838d2f -> dec6b2e7a4365ce734669da08930131e4240a3a3: pending 32.341213 -> 0.628305 B/RPC
(-98.0573%), QPS -0.0703%, CPU +0.4191%, both AB/BA and sync guard passed.
Trace 199 -> 2 queued continuation ticks, total 200 -> 3, zero loss/missing stacks.
All correctness jobs passed (762 integration). [Paired](https://github.com/SunSi12138/SharpLink/actions/runs/47157189660/artifacts/15752267058),
[trace](https://github.com/SunSi12138/SharpLink/actions/runs/47157189660/artifacts/15752705926).
R1 STOP_AB and R2 strict-zero FAIL remain unchanged.

#1064, #1065 and #1066 are now merged; target exact dev 0299c0e8ef9eaae5e4ae3ffb7d5dd536731daba5. Construct a
two-parent merge from the current dev tree plus only the R2 increment. The
original generator source and shape test baseline blobs are identical in
old parent and current dev, so preserve the exact historical R2 emitter/shape
test blobs. Reconcile the overlapping helper test without discarding the
merged #1065 reviewer coverage: dedicated publication pool identity, blocked
publisher timeout, exact post-exit reuse, real TCP shutdown and collectible
ALC unload. Explicitly select a non-neutral context in the old delegate-path
identity test; separately check actual neutral builder identity, publication
barrier and overflow completion. In real TCP shutdown tests prewarm the exact
dedicated pool, then identify the live owner using actual registration state
(delegate Target or generated owner's public builder Task); no CLR private
reflection. Keep all existing ready/contextful physical resource and no-late-
response assertions. Retain original new R2 tests for context collection and
completion races. No shipping source change from validated R2.

Use current dev's existing review-host runner with explicit fetched dev SHA,
32768 warmup, unchanged measured windows and A/A, AB, BA, sync thresholds.
Fail closed on missing RPC allocation stacks. Fresh official CI and exact-dev
qualification are required for this new combination; historical evidence is
not relabeled. Hosted remains directional, dedicated optional. Resident and
latency compatibility review still open, no merge. The independent residual
allocation probe stays pinned to the historical measured R2 SHA.
