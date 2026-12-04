# C03 residual exact-scope attribution (evidence only)

Frozen production and benchmark inputs: #1067 R2 dec6b2e7a4365ce734669da08930131e4240a3a3.
Its [paired receipt](https://github.com/SunSi12138/SharpLink/actions/runs/47157189660/artifacts/15752267058)
passed 32.341213 -> 0.628305 B/RPC, QPS -0.0703%, CPU/RPC +0.4191%, strict-zero FAIL.
[Raw trace](https://github.com/SunSi12138/SharpLink/actions/runs/47157189660/artifacts/15752705926)
candidate B: 655360 measured RPCs, 0 lost events, 0 missing stacks, exactly three sampled ticks:
- window 5: Byte[] 4120 at SharedArrayPool<byte>.Rent -> StreamPipeWriter.AllocateSegment ->
  GetSpan -> SendPump.WritePendingBatch -> FlushAndReleaseAsync.
- window 7: QueueUserWorkItemCallbackDefaultContext<object> 32 at CLR
  ManualResetValueTaskSourceCore<bool>.OnCompleted -> ObserveReadyInvocation.
- window 9: same 32 B type, CLR OnCompleted -> AsyncTaskMethodBuilder.AwaitUnsafeOnCompleted ->
  SendPump.RunAsync.MoveNext. The inlined source is not resolved by that stack.
These are samples, not an exhaustive count. Do not divide their summed object sizes by RPCs
or use AllocationAmount64 as exact attribution.

## Exact counters within the diagnostic binary

Copy source-only overlays into temporary detached worktrees at the exact R2 SHA. No shipping
code or measured handler/workload committed. Use GC.GetAllocatedBytesForCurrentThread around
synchronous registration/publish/transport operations; never wrap or replace an awaiter
or pass a different continuation to the real source. Count invocations, nonzero scopes,
inclusive and nested-exclusive bytes, exact 32/64/4120 B scope occurrences and other bytes.
A scope encloses synchronous dynamic extent, not necessarily a single allocation. An inline
consumer may execute other code; exclusive counters subtract measured nested scopes, not
unmeasured nested work. All scopes end before any await. A combined atomic window/count
gate prevents opening after closure; join in-flight scopes before the final GC snapshot,
report number still open at close. Process byte remainder remains explicitly unassigned.
These instrumented allocations are exact for this run and not transferable to the old trace.
Counters may perturb race frequencies and generate additional work; record controls.

ReadyInvocation splits already-completed branch, cached delegate misses, registration,
generated output core registration (observed pending/completed) and publication. Record
neutral vs fallback actual builder registration, new owner misses, original HandlerSlot
registration and publication. OnCompleted pre-status is an observation: allocation can
race even after Pending was observed. WakeupSignal instruments idle/timed arm, exact
core registration at the source (including late observed completion and non-default flags),
signal/latch/deadline publication. Source site measurement identifies the otherwise inlined
RunAsync idle/timed wake registration without introducing a custom awaiter. Other
SendPump async helper registration is not directly measured by these source scopes;
unexplained bytes remain in the remainder, not forced into wake attribution.
Split TCP output GetSpan/Advance/FlushAsync initiation by client/server; read initiation,
read advance, read await initiation, packet writer pool rent/return, client request source
registration/publication. Do not scope across pending async transport operations.

Preflight deterministic direct allocations with nested scopes and compare exact bytes
to independently observed array sizes; actual ManualResetValueTaskSourceCore<bool>
early and late registration 64 repetitions, validate 32 B signature empirically.
A separate managed EventListener enables System.Buffers.ArrayPoolEventSource at
Informational only and records each BufferAllocated event, element count, reason,
4096-element count within active site. A fresh private byte pool must emit exactly one
4096-element allocation during calibration. The listener is NOT enabled in scoped
byte mode. It can perturb the pool/runtime and allocate its own event objects; its
counts describe its own run, never use its allocation bytes as a correction factor.
Array events report lengths not exact bytes or types except where code establishes type.

## Fixed matrix

On one GitHub-hosted runner, choose up to four distinct exposed physical cores, record
actual topology, SDK and binary/overlay hashes. Fresh processes in fixed order per profile:
unmodified (only common M01 parser/binding-drain overlay), instrumented-disabled,
instrumented-scoped, instrumented-array-events. Pending c8, pending c1, sync c8.
32768 and 131072 RPCs per worker per window, two repeats, original harness-only and
injected-tail controls, original exact raw-zero predicate, Meter Off and no workload edits.
All receipts require correct results, exact requested/registered/published/consumed handler
counts and binding/resource drain. Report every raw window and unassigned remainder;
if scoped bytes exceed raw process total, mark accounting inconclusive. No retry-until-pass,
no gate change or claimed latency/CPU/strict-zero improvement from instrumentation.
No modifications to #1064-#1067, no PR merge, no private CLR APIs. Any later optimization
must be evaluated without this instrumentation against the original workload.


## Diagnostic build correction (2026-12-04)

The first two workflow runs [47242020730](https://github.com/SunSi12138/SharpLink/actions/runs/47242020730)
and [47242172913](https://github.com/SunSi12138/SharpLink/actions/runs/47242172913) stopped
before any RPC measurement while compiling the temporary Abstractions probe: CS1591,
missing XML documentation for its cross-assembly diagnostic API (81 errors).
Retain both original failure receipts ([1](https://github.com/SunSi12138/SharpLink/actions/runs/47242020730/artifacts/15791213656),
[2](https://github.com/SunSi12138/SharpLink/actions/runs/47242172913/artifacts/15791838228)).
The second push was a workflow-trigger correction before the first build result was available;
neither run produced allocation evidence.

Document every public diagnostic type/member/enum site. Express cold receipt DTOs as
explicit documented read-only properties instead of positional records, so there are
no undocumented synthesized properties. Preserve constructor arguments and JSON
property names. No CS1591 suppression, global build policy change, product change,
measurement-site change, calibration weakening or workload/threshold change.
The original exact R2 SHA and all four modes/three profiles remain frozen.


## Diagnostic overlay scope correction

[47244778569](https://github.com/SunSi12138/SharpLink/actions/runs/47244778569)
compiled the documented Abstractions probe successfully, but the generated
TransportConnection overlay failed CS0136: a nested using declaration named
probe collided with a later enclosing ReadAwaitStart using declaration.
No measurement was executed. Preserve [raw failure](https://github.com/SunSi12138/SharpLink/actions/runs/47244778569/artifacts/15793426616).
Name the short scoped local by its site, and give the ReadAwaitStart
declaration its own name. This changes only diagnostic local identifiers;
no measured boundary, source/continuation behavior, calibration, matrix
or threshold changes. Frozen R2 remains dec6b2e7.
