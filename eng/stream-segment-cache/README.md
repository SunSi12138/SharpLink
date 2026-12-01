# Shared stream-segment cache experiment

This is a follow-up to P01, comparing the instance-local node-free recycler with
the same recycler plus a bounded cache of whole segments across stream calls.
It measures dispatcher allocation, not end-to-end RPC or throughput. The frozen
control is `59c7ad57025e4058e15e40edf1f0412cf2d6f7a7`, including P01 and the
then-current dev changes. The exact candidate is recorded by commit and tree.

The experiment uses its own branch-scoped Actions workflow. It does not change
the historical, manual-only P01 workflow or run on every pull request. Correctness
first runs on the pristine candidate: 58 focused cases and 2,312 full Linux unit
cases, with exact test discovery, zero failures and zero skips. No allocation
budget is raised to admit this change.

## Measurement boundaries

Both source snapshots receive the identical probe and three measurement-only
Interlocked counters: actual producer transitions, actual consumer recycles, and
actual new segments. The new-segment counter replaces the original `Items` array
initializer with a helper that increments a counter and performs the original
`new T[capacity]`. Each new segment also constructs its original credit array.
Neither arm's production runtime sources replace the other arm's sources. The
instrumentation is absent from the committed product and unsuitable for timing
claims. Every pristine runtime `.cs` file, including new partial/cache/budget
files, is hashed; the complete overlay diff, helper, probe and binary hashes are
retained with the raw observations.

`GC.GetTotalAllocatedBytes(precise: true)` is the primary process-wide measure.
Current-thread bytes are attribution, not a substitute for process totals. The
concurrent case additionally records the sum of the workers' own thread counters;
its main-thread counter mostly measures the driver. No process/thread difference,
driver constant or warmup cost is subtracted from another observation.

The codec returns an allocation-free `Item(long)` value, using one precreated
payload. Ordering, item count, encoded-byte credit, physical-owner return and
exact capacity behavior are checked without per-item closures, tasks, reflection
or formatted strings. Normal message and disposal paths must complete synchronously.

| Case | Included work and purpose |
| --- | --- |
| `first-use-257` | The first measured Item dispatcher use in a fresh probe process, before deliberate generic/pool preparation or cache introspection. Includes one 257-item lifecycle and first-use costs. It is not advertised as complete process startup; probe and tracker setup precede it. |
| `empty-driver` | 196,608 iterations of the no-work driver; the normal path must be exactly zero on both counters. Never subtracted from other cases. |
| `held-crossing` | 196,608 items with an existing 48-slot working set, 8,192 asserted transitions and recycles, no new segments. Active window and final physical return are separate; measured warmup/preparation is also reported. Both arms already contain P01. |
| `lifecycle-16` | 4,096 complete short streams, including rental and physical return. The original static dispatcher pool remains in the costs. |
| `lifecycle-65` | 4,096 complete streams with an instance-retained working set at or below 256; checks that shared caching does not disturb existing reuse. |
| `lifecycle-257` | 4,096 complete burst streams that still shrink to 16 after every physical return. This is the main cross-call cache-reuse case. The 64 preparation streams and their allocations are separately reported. |
| `cold-cache-257` | One full 257-item lifecycle after clearing dispatchers and this T's cache. Generic/JIT preparation has already occurred, and the snapshot verifies an empty cache. Cache misses and the shrink replacement are included. |
| `saturated-32x4096` | Eight waves of 32 simultaneously live 4,096-item streams, driven synchronously. All working sets coexist before any return. The finite per-type cache cannot retain them all; the measured window must include real new-segment fallbacks. Two preparation waves are recorded separately. |
| `concurrent-16x257` | Sixteen persistent workers each execute 128 complete 257-item streams during the measured phase. Thread construction occurs outside it. Four preparation phases and their process allocations are recorded; exact item/credit/owner counts and ordering are checked for each worker. Scheduler/synchronization activity remains in raw process totals. |

Pool snapshots are taken only outside measured windows. The candidate reports
retained segments and array-element storage bytes for this type and the global
budget, plus limits. The baseline reports `HasSharedCache=false`. These counters
are **not** retained managed-heap size or RSS: object/array headers, pool metadata,
per-dispatcher retained segments, active streams and application payloads are not
included. The correctness tests separately exercise multiple types sharing a
budget, oversized values, collectible types and physical-owner failure paths.

The per-worker physical owner records the returned capacity inside its Dispose
callback, before the dispatcher becomes rentable. Reading dispatcher state after
the disposal call returns would race another worker's next rental generation.

## Controls and conclusions

The runner executes two real A/A baseline pairs, one candidate positive-control
process, then four pairs in A/B, B/A, A/B, B/A order. The positive control allocates
one observable `new byte[64]` per held-crossing item; both primary and attribution
counters must detect at least its payload bytes. In other applicable cases the
injection is per complete stream, and raw injection counts identify that boundary.

Different A/A or A/B process windows are preserved and give that case an
`INCONCLUSIVE` verdict. Stable cases report exact paired integer differences and
B/operation, B/item and B/stream normalization using successful counts. Actual
new-segment counts are reported separately and can remain stable even where total
process allocations vary. `COMPLETE` means the experiment and its controls ran;
it is not a blanket performance pass. Improvement, unchanged, regression and
inconclusive verdicts remain per case. Any workload/credit/ownership mismatch,
missing candidate cache evidence, nonzero no-work driver or undetected allocation
positive control fails the experiment.

All first-use, cold-cache and preparation windows are retained. No warm result is
relabeled as cold or amortized by hiding setup. The experiment does not establish
throughput, CPU, P99, forced-pending-wait, AOT, real-message codec allocation,
heap/RSS limits or RPC allocation. C++ native allocation is not compared with a
.NET-only GC counter.

Run through **Stream Segment Cache Experiment** in Actions. The harness rejects
local allocation runs. Review `summary.json`, every raw sample, A/B identities,
overlay patches, SDK/runtime/GC metadata and the pristine test receipts together.
