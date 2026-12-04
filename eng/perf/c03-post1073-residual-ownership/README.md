# Post-1073 residual allocation ownership — diagnostic only

Frozen actual merged dev: bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077.
The withdrawn #1075 candidate has no demonstrated site saving:
[final experiment 47303952059](https://github.com/SunSi12138/SharpLink/actions/runs/47303952059).
Across 83,886,080 measured RPCs it observed 29 actual writer creations:
12 original, 17 candidate, all with zero observed retained count, each
40 B shell and 1,048 B activation; no recovered writer and no growth rent.
This motivates investigating concurrent demand, not retrying a positive
count. Zero observed count is not atomic proof that the pool was empty.

Prior [deep census 47263597468](https://github.com/SunSi12138/SharpLink/actions/runs/47263597468)
also found occasional 216 B ReadStart extents in inner.ReadAsync, not
yet an identified managed type. Do not infer an object type from its size.

## Fixed arms and validity

Use the exact merged product, no shipping source or benchmark changes
in this branch. All instrumentation is in disposable worktrees. Same
#1073 deferred positive-control M01 overlay, exact physical drain,
handler counts, raw process-wide counter and exact strict-zero predicate.
Pending and sync, c8, eight repetitions each of 65536 and 262144 calls
per worker, 20,971,520 measured RPCs per arm. Warmup 32768 per worker.
Four fixed fresh-process diagnostic modes per profile:

- Raw: uninstrumented product, only the already-qualified M01 overlay.
- Rare: per-client/server exact new-writer count, constructor and activation
  extents; observed retained count at miss; actual ArrayPool rent call and
  allocating-scope counts on backing array acquisition and growth; separate
  ReadStart and ReadAwaitStart exact current-thread synchronous scopes.
  No counter or lock on successful retained-writer dequeue. Read scopes
  measure every read and may perturb race frequency.
- Inventory: same observation plus per-pool successful checkout, return,
  direct Dispose, drop/drain and in-flight/peak/pending/returning counters;
  per-writer ownership stamp and monotonic lease-duration observations.
  Compare initial and final retained stock, per-window new counts,
  and the instantaneous observations at every new writer. Return interval
  is from successful lease deactivation to Return exit, and may include
  a concurrent subsequent checkout. Snapshot values during a miss are
  observations, not an atomic inventory.
- Inventory-extended: identical instrumentation but fixed 131072 warmup
  per worker, independent process; no adaptive warmup or omitted first
  window. Evaluate the effect on observed new-writer occurrences, not
  on a redefined strict-zero result.

All measured windows and warmup/positive controls are preserved. At
drained inventory boundaries require no active/pending/returning owners,
no foreign ownership, starts equal successful rents, rents equal returns
plus direct disposals, creations equal retained plus drops/direct
disposals/drained writers. An unsettled snapshot is inconclusive, not an
excuse to extend the measurement drain. Event lists are bounded and
overflow invalidates exact occurrence claims. Per-instance locks only
serialize rare event publication and out-of-window snapshots. All counters,
lists and per-writer fields are diagnostic only. Inventory instrumentation
adds atomics, clock reads and extra fields to real writer shells; its byte
extents and QPS cannot be treated as production allocations or timing.
ArrayPool rent extents include runtime allocations inside the scope, not
exact counts of every managed object. Nested activation and rent extents
overlap and must not be summed. Each arm runs on a hosted runner; do not
infer causal differences between independent machines or interpret the
census as throughput qualification.

## Independent allocation type trace

Trace-only uninstrumented product with the same two sizes/eight repeats,
original fixed warmup, original trace boundaries and enumerated binding
drain. No diagnostic probes or positive control injection in this separate
run; it is explicitly not qualifying. Use pinned dotnet-trace and the
existing trace-reader, adapted only in a disposable copy for both
profiles and focused stack categories. Preserve markers, type names,
sampled object sizes, complete stacks and lost-event receipt. A valid
trace with no sampled ReadStart stack still leaves its allocation type
unresolved. Sampled ticks are not exact occurrence counts; a 216 B scope
can contain multiple allocations. Do not assume a type from an equal size
or from a distant stack frame. A trace failure remains preserved.

## Decisions after evidence

1. Examine client/server inventory and each observed miss: actual peak
   demand, ongoing return/publication, drops, retention and owner counts.
   Compare ordinary and extended warmup, including all measured windows.
   A last-six-window plateau is limited evidence, not a guarantee of
   indefinite stability or proof of normal pool growth.
2. Classify ReadStart extents by peer, exact byte size and sync/pending
   result, then inspect independent sampled allocation type/stacks.
   Do not sum nested extents or infer that a matching sampled stack
   accounts for all raw residual bytes.
3. If an avoidable repeated or intermittent real RPC path is supported,
   propose an isolated candidate and test exact occurrences and raw
   performance against actual merged dev. Otherwise distinguish normal
   expansion, startup, and unassigned/background allocations before
   designing a measurement-mode change. Unresolved is not non-RPC.
4. Call-state residual growth and unassigned bytes remain subsequent
   diagnostic work if not covered here. No automatic qualification,
   subtraction, production preallocation, optimization, or merge.

## Diagnostic-only repair after run 47348160008

The first census jobs stopped before the measurement on a test-only wrong
module attribute (`evidence.FIXTURE` instead of `evidence.stable.FIXTURE`).
Correct the reference; preserve both source-anchor tests and all eight
census arms, unchanged workload and exact accounting.

The original two traces did run 20,971,520 RPCs each, with 102/102 markers
and zero lost events. Each recorded two sampled warmup RPC allocations
but no sampled measured RPC allocation. Archived trace-only receipt totals
(including marker costs, NOT qualifying allocation evidence): pending
15,032 B and sync 12,552 B. Both original trace jobs correctly remained
inconclusive for allocation-type attribution. Preserve their artifacts
and decisions at the original commit and run.

Distinguish trace acquisition integrity from attribution coverage in the
new reader. Require complete markers, no loss, no measured RPC tick
without a stack, and a positive sampler witness (a real warmup or measured
RPC allocation tick with a stack). A complete trace with a working sampler
but zero measured ticks is explicitly `TRACE_COMPLETE_NO_MEASURED_TICKS`.
That permits the diagnostic acquisition task to finish successfully, but
leaves type attribution unresolved. Missing markers, lost events, missing
measured stacks or absent sampler witness still fail. Record raw trace
bytes separately without subtracting trace overhead. The exact counts
in the independent census remain the primary evidence; no change to the
strict-zero predicate, product, workload, or production performance gates.
