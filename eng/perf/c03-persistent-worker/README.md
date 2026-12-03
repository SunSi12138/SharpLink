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
