# Stream segment allocation evidence

This is a dispatcher allocation experiment for #1001 P01. It does not measure
end-to-end RPC, throughput, latency, contention, forced asynchronous waiting, or
retained-memory pressure. Correctness tests run against the pristine candidate
before the allocation experiment starts. No allocation budget is increased.
Both test steps require exact receipts: 51 focused tests and 2,305 full Linux
tests, with every case successful and none skipped. A zero or reduced discovery
cannot be treated as a pass merely because the test process exits successfully.

## Reproduction and identities

The `Stream Segment Pool` Actions workflow is manual-only. Its default
`candidate_sha` is the exact reviewed historical candidate
`c7867e05ea417ea38d97a3d9c835319c0700613e`. It checks out that commit and
compares it with the fixed baseline `008489317b8e1744440845c32dc329176043d140`.
The case census is intentionally pinned for historical reproduction, not a
long-term PR check. Use a separate, explicitly pinned comparison for future
changes; do not enter a moving branch or PR merge ref as the candidate.
`run.py` deliberately refuses local allocation runs.

The runner creates separate detached worktrees and builds both with the same SDK,
runtime, machine, workstation GC, and tiered compilation disabled. The artifacts
record original source commits and trees, SDK/runtime patch, OS/architecture/CPU,
GC mode, source overlay hashes, binary hashes, build logs and every raw sample.

Both worktrees receive the identical probe source and partial-class counter file.
Two identical `long` increments count actual producer segment transitions and
consumer segment recycling. The increments are placed immediately before the
existing `Next` publication and `Published` reset, respectively. The generated
patch for each source snapshot is saved. These are **instrumented binaries built
from the recorded source SHAs**, not pristine product binaries. Counters are
single-threaded measurement aids and are absent from the committed product.
Instrumentation is suitable for this allocation comparison, not timing claims.

## Workloads and windows

Every payload and callback is created before measurement. A nonallocating codec
produces sequential value items; the synchronous driver checks exact delivery,
ordering, encoded-byte credit, and physical-owner disposal. No per-item task,
closure, reflection, assertion-message formatting or output is created by the
driver. Unexpected asynchronous completion fails the workload.

| Case | Purpose | Normalization and complete boundary |
| --- | --- | --- |
| `empty-driver` | Same call loop and injection branch, without dispatcher work | Raw bytes / successful loop operations; must be exactly zero. It is not subtracted from other rows. |
| `held-crossing` | One warm dispatcher, alternating reuse of 16/32-item segments; 196,608 measured items and an asserted unchanged capacity of 48 | Report active bytes / actual items and actual recycles. Report final Complete/terminal consumption/Dispose bytes separately. Final physical return is checked. This is an existing stream window, not a full cold stream. |
| `lifecycle-16` | 4,096 complete short streams with no segment crossing | Rent through physical return is included: B/stream and B/item. The unchanged static dispatcher `ConcurrentStack` remains part of these totals. |
| `lifecycle-65` | 4,096 complete buffered streams reusing retained segments | Both construction/consumption of the item batch and all required cleanup are counted; capacity must remain at or below 256. |
| `lifecycle-257` | 4,096 complete buffered streams exceeding retention threshold | Includes segment/array misses and replacement of the first segment on shrink. Returned capacity must be 16. The new free-link field increases each newly allocated segment's size; that cost remains in the measured total. |
| `cold-dispatcher-warm-type` | Clear the pool, then allocate one dispatcher and a 257-item burst | Captures cold dispatcher/segment preparation and complete cleanup. The generic type and JIT are already warm; this is not process/type startup. |

`GC.GetTotalAllocatedBytes(precise: true)` is the primary counter.
`GC.GetAllocatedBytesForCurrentThread()` is recorded for attribution. There are
no background workload workers; the one producer/consumer runs synchronously.
The held stream's active and return windows are adjacent in the result, and both
are included in paired total differences. They are not relabelled as free cold
work. Each raw row contains integer bytes, successful operation/item/stream
counts, actual segment transitions/recycles, capacities, credit and physical
return counts. Derived decimal ratios never replace those integers.

## Ordering and verdict

The runner performs two real A/A baseline pairs first. Every window and workload
count must match exactly. The empty driver must be zero. Any unexplained A/A or
driver allocation is **INCONCLUSIVE**, and A/B is not started; no arbitrary noise
constant is deducted.

A positive control then stores a fresh 64-byte array in a static sink on each
measured held-stream item. The strict zero gate must reject it, and both counters
must observe at least the total payload bytes. The driver records its actual
injected object count; it does not assume an object-header size.

Finally, four paired runs alternate `A,B` / `B,A`. Both sides must have identical
successful work and segment-transfer counts. A candidate warm held-crossing
window passes the local zero-allocation criterion only when both raw byte
counters are exactly zero. Nonzero allocation is reported as **INCONCLUSIVE**
pending attribution, not rounded to zero. Other lifecycle/cold/shrink rows
report their complete observed costs and paired differences without imposing a
zero claim. All raw outputs survive failure; `summary.json` states the verdict.

The workflow does not establish an end-to-end B/RPC saving or reproduce #1010's
historical 32.21 B/RPC result. A subsequent real generated streaming comparison
must pin the same source and environment identities, use fixed sessions and
long-lived workers, separate B/stream from B/item, include short/long and forced
pending streams, verify credit/dispatch/send/pending/physical-tail drain, and
retain every raw process-allocation sample. Keep tracing for attribution separate
from repeated untraced quantitative runs. Do not infer that qualification from
this focused dispatcher result.
