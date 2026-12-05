# C03 retained TCP reader: 32 B startup attribution

Diagnostic-only branch, frozen prototype 09138c25659819034edfb028c57e92bf78838b2e
on actual merged dev 6a955b662f396074195057318dedb075f9271d85.
[Prototype run 47462130288](https://github.com/SunSi12138/SharpLink/actions/runs/47462130288):
2416/2416 candidate unit tests, 773/773 integration each arm, pending
raw non-regression passed. Both census lanes failed the original strict
site-event gate. Across four paired census comparisons, the original
216 B ReadStart extents fell from 42 to zero, total observed read scopes
43 to 33, bytes 9152 to 1200. In sync the candidate recorded 7 extents /
224 B and 22 extents / 704 B; pending BA recorded three extents / 192 B
including two exact 80 B extents. This suggests a new 32 B signature
but the old histogram did not explicitly count 32 B. Do not treat
averages as exact per-event sizes. Preserve the original failure and
all gates; no product or prototype change, no retry until green.

## Hypothesis and fixed experiment

.NET 10.0.15 source shows that configured ValueTaskAwaiter.UnsafeOnCompleted
passes a cached action trampoline and the continuation to the actual
socket source's ManualResetValueTaskSourceCore.OnCompleted. On a late
registration, Core queues the callback with UnsafeQueueUserWorkItem;
the ordinary callback-state overload constructs a work-item wrapper.
A compiler async builder has a special runtime state-machine box
path, which the hand-written retained reader's action does not use.
See [configured awaiter](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/ConfiguredValueTaskAwaitable.cs),
[socket source](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Net.Sockets/src/System/Net/Sockets/Socket.Tasks.cs),
[Core](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/Sources/ManualResetValueTaskSourceCore.cs)
and [thread-pool work queue](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Threading/ThreadPoolWorkQueue.cs).
The wrapper is a hypothesis until the exact site is reproduced.

1. Independent controlled real loopback TCP NetworkStream read; no
   mocked scheduler or private runtime mutation. For early registration,
   start a genuinely pending receive, register the cached action, then
   send. For late registration, start the pending receive, send, observe
   completed status without consuming, then register. Measure only
   UnsafeOnCompleted current-thread bytes; wait for exactly one callback,
   consume exactly once and verify the byte. Sixteen warmup pairs, 128
   measured pairs. Require 0 B early, 32 B late on every measured pair;
   otherwise preserve inconclusive receipt. Record actual runtime patch.

2. Actual prototype TCP RPC, same fixed c8 deferred-control measurement
   as the preceding run, pending and sync, eight repeats of both
   65536/262144 per worker, 20,971,520 RPCs per process. Keep original
   whole-start, forward and async-finish counters and exact raw strict
   zero predicate. Add exact size histogram for 32/80/216/other B on
   eight synchronous start subscopes: caller registration, buffer
   acquisition, socket start, initial status, arm, subscription,
   synchronous finish and prefix. Record whole-start/forward/async-finish
   size histogram using the original counter extent, not a second byte
   interval. Positive scopes have an observation lock; zero scopes do not.
   Do not sum nested whole and inner extents. As before, inner async
   finish that runs inline on the starting thread is already included
   in the encompassing start; only separate-thread async finish is
   counted separately. Subscope totals can differ if a window boundary
   cuts an operation. Preserve all differences, don't attribute missing
   bytes to non-RPC or subtract from the raw receipt.

3. Run two independent diagnostic modes per profile: sites with no extra
   status query, and status with a second status observation immediately
   before subscription (outside measured subscription bytes). The latter
   counts actual registration calls, already-complete status and exact
   32 B subscription observations, including how many were already
   complete before registration. False status is not proof of early
   registration: completion may cross the subsequent race. The extra
   observation/atomics change timing; never interpret the two modes as
   production throughput results or unbiased crossing probabilities.

## Decisions

An exact calibration and actual 32 B subscription scopes support the
late-registration mechanism. If total and subscopes reconcile and every
32 B whole-start extent occurs in subscription, prioritize a minimal
variant that moves/rechecks status after arming but before subscription.
The remaining check-to-subscribe race is real: do not claim a status
recheck makes late registration impossible. Avoid a private runtime
dependency, receive cancellation semantics change, new scheduler,
polling or spinning. If a different site is responsible, investigate
that instead. A valid trace/diagnostic receipt with no observed target
remains explicitly INCONCLUSIVE_TARGET_NOT_REPRODUCED; it does not pass
the original product gates. Counter-boundary mismatches fail closed.

No shipping code, benchmark or frozen prototype changes, no modification
of prior thresholds. A subsequent variant must pass the full previous
correctness and independent raw performance and exact site-count gates
against actual merged dev. Do not merge this evidence branch.

## Repair after run 47465168669

The controlled actual socket calibration passed all 128 early registrations
with zero bytes and all 128 late registrations with exactly 32 bytes.
All four RPC diagnostic arms aborted at their initial capture: extending
the result array without limiting the original counter copy loop to the
original counter array caused IndexOutOfRangeException. Copy only the
original counters, then append the unchanged crossing counter layout.
Add exact source-anchor assertions to both overlay tests. No benchmark,
prototype, scope definitions, thresholds or workload change. Preserve the
failed receipts. Re-run the fixed five-arm diagnostic workflow; the
calibration alone does not establish the cause in live RPCs.
