# Post-1073 StreamPipeReader allocation attribution — diagnostic only

Pinned product: actual merged #1073 bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077.
Prior [ownership evidence 47359688100](https://github.com/SunSi12138/SharpLink/actions/runs/47359688100)
reproduced 41 allocating ReadStart scopes of 216 B and four of 80 B over
six instrumented c8 arms of 20,971,520 RPCs each. Both real peers use
System.IO.Pipelines.StreamPipeReader. All positive scopes were at an
asynchronous read start, not the SharpLink wrapper's AwaitReadAsync scope.
Writer stock reached a plateau; do not change it here.

Actual runtime receipt: .NET 10.0.15 (SDK 11.0.100). Inspect matching
[StreamPipeReader](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.IO.Pipelines/src/System/IO/Pipelines/StreamPipeReader.cs),
[pooled builder](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs)
and [CTS](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenSource.cs).
Hypotheses: pooled async state-machine box cache miss (216 B), callback
node freelist miss (80 B). These are not proven types in the RPC workload.

## Independent fixed calibration

Use the same benchmark build graph and actual BCL implementation, not a
hand-copied StreamPipeReader. A controlled always-pending stream, reused
value-task source and one retained 16 KiB MemoryPool buffer per reader
isolate the read startup extent. One synchronous coordinator; no private
runtime mutation, forced GC, or runtime object replacement. Warm eight
batches, hold sixteen pending read results before any result consumption,
repeat 64 times. Record exact thread byte deltas, backing ValueTask object
identity/type, and pending status; follow with 64 sequential reuse
observations. The pooled builder has a thread-local and one per-core
cache slot; fixed four-core affinity bounds the number of reusable boxes.

Then force callback-node exhaustion independently, 64 repetitions per
external/internal case after eight warm controls. Hold the existing free
node in a registration, verify no freelist head, initiate a real pending
StreamPipeReader read while reusing its warmed box. Check exact 80 B
delta, new callback chain head with the previous head as its next node,
same registrations store, type, and callback state. The external case
uses the BCL reader's own registration; the internal case uses the
controlled stream's registration of the token it receives, not a proof
about the real socket implementation. Require the full fixed receipt and
both hypotheses' exact signatures; otherwise preserve an inconclusive
result. Allocation scope bytes are not a general object-by-object count.

## Actual TCP RPC identity witness

Separate processes on exact merged product; same previous rare census
and eight repetitions at 65536/262144 per worker, c8 pending and sync,
32768 per-worker warmup, 20,971,520 measured RPCs per process. Preserve
original raw counters, physical drain and exact strict-zero predicate.
Diagnostic-only read-only DynamicMethod getters inspect actual ValueTask
backing references, external token and reader internal CTS callback-list
heads before/after read start. Observe every backing identity on each
reader in a bounded reference-equality set, record witnesses only on
allocating scopes outside that scope's byte measurement. Keep peer,
window, raw bytes, source type, first observation, node chain evidence
and all unresolved events. Never claim first observation on one reader
is proof of newly allocated object (could have migrated from another
reader); callback lists may change concurrently. An exact signature
plus a matching real-RPC witness is supporting evidence, not exact
runtime object allocation attribution. No missing evidence becomes
zero or non-RPC. Reflection and tracking perturb timings and retain
references; diagnostic results are not performance qualification.

## Decision rule

If the controlled signatures and actual RPC witnesses agree, evaluate a
connection-owned retained read source or a smaller alternative with
equivalent cancellation, EOF, buffer ownership, partial-frame and
completion behavior. The .NET builder cache is runtime-owned; do not
modify private runtime fields or force thread affinity in product code.
A replacement TCP reader would be a larger transport change requiring
independent correctness and real latency/throughput non-regression;
do not commit it merely on matching byte sizes. If evidence remains
ambiguous, require stronger object-allocation tracing before optimizing.
No shipping source, public API, pool cap, measurement subtraction,
qualification gate or auto-merge changes.
