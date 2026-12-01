# Experiment: reuse complete stream segments across calls

This is a follow-on experiment to [#1021](https://github.com/SunSi12138/SharpLink/pull/1021),
within the allocation work discussed in [#1001 P01](https://github.com/SunSi12138/SharpLink/issues/1001).
Its frozen control is `59c7ad57025e4058e15e40edf1f0412cf2d6f7a7`: the current
node-free instance segment recycler plus `dev@29e47081`. The original P01
historical workflow and its measurements are unchanged.

## Review status

[Draft PR #1026](https://github.com/SunSi12138/SharpLink/pull/1026) is **not ready
to merge**. Two dedicated Actions experiments reproduce the serial warm
allocation improvement, but four regular PR regression workflows fail an
existing `ReadOwnershipPipeReaderLifetimeTests` zero-allocation assertion with
98,352 measured bytes. The cause is unresolved. Successful focused tests,
successful dedicated full-suite runs and successful PR Fast runs do not
override those failures. See [Repeated evidence and remaining validation
blocker](#repeated-evidence-and-remaining-validation-blocker).

## Question and scope

The existing 257-item burst grows the dispatcher beyond its 256-slot retention
threshold. Complete disposal shrinks it back to 16 slots. Repeating that workload
therefore repeatedly creates segment objects and their two arrays. The earlier
roughly 16 MiB result covered 4,096 complete stream lifetimes, using a value-only,
nonallocating codec; it was not one stream's retained memory or DTO allocation.

This experiment tests whether a bounded shared cache of whole segments reduces
that repeated growth cost. Each cache entry owns its segment object, `T[]`, and
`int[]` of encoded-byte credits. Cache hits do not create wrapper nodes.

The candidate keeps the existing item admission limit, growth calculation,
single-consumer contract, instance recycling order, disposal state machine,
credit callbacks and physical-owner ordering. It adds no public configuration,
wire change, message-object reuse or delayed decoding. The new cache limits are
experimental constants, not a final memory-tuning API.

## Implementation

The existing instance `_freeSegments` remains the first choice when a producer
crosses a segment boundary. Only a would-be segment allocation consults the
shared cache. The dispatcher constructor and the 16-slot replacement on shrink
also consult it.

The cache is partitioned by closed `T` and exact capacity: 16, 32, 64, 128, or
256. An unknown capacity falls back to an exact new segment. It never substitutes
an oversized array, and the existing `_totalCapacity` calculation still runs
when a segment is added to a dispatcher, regardless of where that segment came
from.

On physical return, an instance with total capacity at or below 256 continues
retaining its own cleaned segments. An instance above 256 still resets to a
16-slot segment. Its old segments are detached, cleared and staged locally;
they become available to other dispatchers only after the physical owner's
`Dispose()` succeeds.

One non-generic budget is shared by all normal item types:

| Limit | Candidate value | Meaning |
| --- | ---: | --- |
| Shared array element storage | 1,048,576 bytes | Sum of `capacity * (Unsafe.SizeOf<T>() + sizeof(int))` for cached segments |
| Shared segment objects | 256 | Also bounds the cached segment/array header count |
| Segments for one closed `T` | 64 | Prevents a single item type from occupying the entire count budget |

These limits cover only the new shared cache. They do not include active streams,
segments retained inside the existing dispatcher pool, decoded user objects,
the per-type bucket arrays, the budget object or synchronization resources. The
payload-byte charge is not an estimate of total managed heap size. Actual
allocated bytes remain a measurement, including object headers and alignment.

The non-generic budget's short `Lock` protects all cache bucket pointers and all
per-type/global counters. Segment allocation and array clearing happen outside
that gate. Normal item delivery and instance-local segment transfers do not
take the new gate. Cache misses, shrink returns and simultaneous independent
streams can contend on it; lower allocation does not establish higher throughput.

Collectible closed types bypass this shared cache, using ordinary allocation
and disposal. The check is `typeof(T).IsCollectible`, including constructed types
such as `List<PluginType>`. Looking only at `typeof(T).Assembly.IsCollectible`
would miss that case. Without the bypass, collectible per-type static buckets
could disappear while leaving non-generic global budget charges outstanding.
The cache introduces no global registry of item `Type` objects.

## Ownership proof

A segment belongs to exactly one of these states:

| State | Owner and links | Permitted next state |
| --- | --- | --- |
| Active | One dispatcher's SPSC data chain; `FreeNext` is null | Instance-free after consumer advances, or prepared during exclusive quiescent shrink |
| Instance-free | One dispatcher's `_freeSegments`; `Next` is null and `Published` is zero | Active in that dispatcher, or prepared on shrink |
| Prepared | A stack-local chain owned by the one successful return operation | Shared after successful physical return, otherwise discarded |
| Shared | One exact-capacity bucket, accounted in the global and per-type budget | Active in one renter, or discarded by explicit test cleanup |

The existing lease transition, completed/disposed/empty checks, owner counters,
waiter-token check and dispatch-state detachment establish exclusive ownership
before shrink cleanup. The post-CAS recheck remains unchanged.

The return winner saves the old active and free heads and replaces every
dispatcher root (`_firstSegment`, `_consumerSegment`, `_producerSegment`,
`_freeSegments`) before preparing the old segments. Preparation clears
reference-containing item arrays and every encoded-credit array, resets
`Next`/`Published`, and uses `FreeNext` for the local prepared chain. Plain-value
item storage retains the original clearing policy; it is overwritten before
the next `Published` release makes a slot readable.

No prepared segment is reachable from a shared head while `owner.Dispose()` is
running. If that call throws, the pending links are removed and the segments
are discarded. The original exception propagates and the dispatcher is not
published to its pool, preserving the pre-existing failed-owner-return behavior.

After successful physical return, each shared publication holds the cache gate.
It checks and charges both budgets and changes one bucket head. The producer
that takes it holds the same gate, removes that head, clears `FreeNext`, and
deducts the charges before taking exclusive ownership. This gate is the
linearization and memory-publication boundary; no recyclable-node CAS or ABA
argument is required.

The prepared-chain publisher saves its local successor before publishing a
segment and never touches that segment afterward. A different thread may
immediately rent and overwrite it. Cache rejection leaves `FreeNext` null and
retains no reference, so full caches and oversized segments fall back to GC
without changing stream admission or capacity.

The same `FreeNext` field serves three mutually exclusive free states. It never
serves both the active data chain and a free chain. A shared segment's arrays
contain no callback, codec, lease or physical-owner reference.

## Regression coverage

The existing P01 and lifecycle regressions remain active. The new focused cases
cover cross-dispatcher segment identities and cleared storage, exact capacity
boundaries, abort/registration and throwing physical-owner tails, concurrent
independent streams, global count and byte budget saturation, oversized-value
fallback, and collectible constructed item types.

Tests use isolated instances of the same internal budget class. A test switches
only its own quiescent closed item type, clears it before switching back, and
leaves the production default budget unchanged. This avoids making results
depend on caches populated by unrelated tests. No production caller switches
budgets, and no public budget override is added.

## Allocation evidence protocol

The dedicated experiment workflow builds the pristine candidate first, requires
exact focused and full Linux unit-test receipts, then constructs separate
baseline and candidate worktrees. Both receive the same measurement-only probe
and counters; committed runtime sources contain no allocation counters.

The experiment reports process-wide `GC.GetTotalAllocatedBytes(precise: true)`
as the primary counter and thread-local bytes as attribution. It retains raw
first-use, cold-cache, warmup, measured operation and final-return windows.
Neither warmup nor process noise is subtracted from reported totals.

The probe includes the existing empty-driver, held-crossing, 16/65/257-item
complete lifetimes and cold-dispatcher cases, plus cache saturation and
concurrent independent-stream cases. Actual segment constructions and transfers
are counted with identical instrumented operations in both arms. The counter
overlay is for allocation attribution, not throughput measurement.

Repeated A/A runs diagnose reproducibility, a deliberate byte-array allocation
per item verifies sensitivity, and alternating A/B order reduces order bias.
Unstable process totals remain visible and are marked inconclusive for a
precise saving. Pool snapshots record payload-byte and count charges separately
from allocated-byte totals. Baseline identities, every instrumented source,
binary hashes, SDK/runtime, GC settings and raw samples are retained as Actions
artifacts. See `eng/stream-segment-cache/README.md` for runnable commands.

## Observed Actions results

The completed evidence is from [run 46547063040, attempt 1](https://github.com/SunSi12138/SharpLink/actions/runs/46547063040):

- Baseline: `59c7ad57025e4058e15e40edf1f0412cf2d6f7a7`, tree `0ac176338736bb2b3f7471b005df835efda03134`.
- Tested candidate: `cb7d04dfc0789264ab88ca2a3895f45683a7884c`, tree `a53f747d31b4e49062c8db5ebc27bf74ae9795ee`.
- Artifact: `stream-segment-cache-cb7d04dfc0789264ab88ca2a3895f45683a7884c-attempt1`, ID `15438808250`.
- Downloaded artifact ZIP SHA256: `9d2ea80122437975bb27e10d23be85d3a487feba7ad3b2146697333f4424a5c1`, matching the Actions artifact digest.
- Ubuntu 24.04.5 LTS, x64, four reported processors; SDK 10.0.115; the probe ran on .NET 10.0.15, workstation GC, Interactive latency, with tiered compilation disabled.

Pristine candidate build succeeded with zero warnings and errors. Exact test
receipts are **58/58 focused** and **2,312/2,312 full Linux unit tests**, with zero
failures and zero skips. Both instrumented probe builds also had zero warnings
and errors. All 137 baseline and 139 candidate pristine runtime source hashes
were checked against their respective Git commits after downloading the
artifact. Probe, project and runtime-overlay hashes match between the two arms.
The result-recording commit `1bf57e7bead3c4c3d102d39fc75786b3dc0cbc5f`
changed documentation only. Later test-fixture and diagnostic changes are
identified separately below; they must not be represented as this tested tree.

### Stable cases

The following process-wide totals were identical in all four A/B pairs, and all
four A/A controls and later A observations agreed. Totals include physical return
but exclude the separately reported preparation windows. No process noise was
subtracted. Counts and credit reconciliation passed in each run.

| Case and measured workload | A process bytes | B process bytes | B minus A | New segments A → B | Verdict |
| --- | ---: | ---: | ---: | ---: | --- |
| First observed use, one 257-item stream | 5,408 | 5,552 | +144 | 7 → 7 | REGRESSED |
| Empty driver, 196,608 iterations | 0 | 0 | 0 | 0 → 0 | UNCHANGED |
| Held stream, 196,608 items / 8,192 transfers | 32 | 32 | 0 | 0 → 0 | UNCHANGED |
| 4,096 complete 16-item streams | 131,072 | 131,072 | 0 | 0 → 0 | UNCHANGED |
| 4,096 complete 65-item streams | 131,408 | 131,408 | 0 | 0 → 0 | UNCHANGED |
| 4,096 complete 257-item streams | 16,843,088 | 131,408 | -16,711,680 | 24,576 → 0 | IMPROVED |
| Eight waves of 32 simultaneously live 4,096-item streams | 13,891,920 | 12,597,904 | -1,294,016 | 5,888 → 5,128 | IMPROVED |

For the held stream, the **active window is exactly zero on both process and
thread counters**; the separate final-return window is 32 bytes in each arm.
The table's 32 bytes must not be mistaken for a per-item cost.

The warm 257-item result normalizes to **4,112.08203125 → 32.08203125 process
bytes per complete stream**, an exact reduction of **4,080 bytes/stream** in
this workload. That is 16.062820434570312 MiB → 128.328125 KiB for all 4,096
streams, a 99.21981052405592% reduction in the measured dispatcher allocation.
Thread attribution is 16,842,752 → 131,072 bytes, or 4,112 → 32 bytes/stream;
the 336-byte process/thread difference in each arm is retained in the primary
totals. It is not removed as a presumed background constant.

Every 257-item stream still peaks at 288 slots and physically returns with 16.
The candidate ends this serial case with six cached segments and 3,456 bytes of
array-element storage. Those counters exclude object/array headers and the
dispatcher-retained 16-slot segment. The warm allocation result is not a total
heap or whole-RPC allocation measurement, and the full lifecycle is not zero
allocation.

The saturated case saves 5,054.75 process bytes per complete stream (9.314882320082466%
of this measured allocation), while still constructing 5,128 segments. The
candidate ends with 64 cached segments and 145,920 payload bytes. Its peak
capacity remains 4,320 and its return capacity remains 16. This explicitly
demonstrates finite-cache fallback instead of assuming enough storage for every
concurrent working set.

### First-use, preparation and unstable cases

The first observed use regression of **144 bytes** is part of the result. The
first-use window contains seven segment constructions in both arms and the
candidate's initial cache setup. It does not measure complete process startup.

Preparation is included as separate raw evidence, not hidden or amortized into
the steady-state figures:

| Preparation workload | A process bytes | B process bytes |
| --- | ---: | ---: |
| Held-stream rental and 4,800 items | 1,272 | 1,272 |
| 64 complete 16-item streams | 2,832 | 2,832 |
| 64 complete 65-item streams | 4,192 | 4,192 |
| 64 complete 257-item streams | 263,952 | 6,912 |
| Two waves of 32 × 4,096-item streams | 3,497,984 | 3,327,056 |
| Four phases of 16 × 128 × 257-item streams | 33,713,200–33,715,056 | 331,992–342,368 |

The concurrent preparation row shows the observed ranges from the four A/B
pairs; raw per-run windows are retained in the artifact. These preparation
windows occur after first observed generic use and are not process-cold figures.

Two cases are **INCONCLUSIVE for an exact process-allocation saving**:

- `cold-cache-257`: A/A process totals are `[4896, 4896, 5232, 5232]`.
  The four A/B A totals are `[4896, 5232, 4896, 4896]` and B totals are
  `[5232, 5232, 4896, 4896]`. Each arm constructs seven segments and attributes
  4,896 bytes to the driving thread. Thread agreement does not override the
  unstable process counter.
- `concurrent-16x257`: each measured phase completes 2,048 streams and 526,336
  items. A/A process totals are `[8421792, 8421712, 8421712, 8421376]`.
  All four A/B A totals are 8,421,712 bytes; the B totals are
  `[65536, 67440, 66208, 65872]`. B's new-segment counts are `[0, 4, 0, 0]`,
  while A constructs 12,288 in each phase. The candidate has much lower observed
  allocation, but neither a fixed concurrent saving nor universal zero segment
  construction is established. Worker-thread byte sums remain attribution only.

The positive control allocated an observable 64-byte array for every held-stream
item. Both counters detected **17,301,504 active-window bytes for 196,608
injections**; the ordinary empty driver remained zero. All paired workloads,
credit amounts, physical-owner counts and capacity invariants matched. The
experiment status `COMPLETE` means those controls and observations completed;
it does not turn the two inconclusive rows into passes.

This evidence supports continuing the bounded-cache experiment. It establishes
the serial warm allocation benefit and its finite-cache/first-use costs, but
does not establish CPU, throughput, tail latency, Server GC behavior, application
DTO allocation, AOT or end-to-end RPC improvement. In particular, the added
shared gate still needs a timing experiment before a production performance
claim.

## Repeated evidence and remaining validation blocker

### Second complete allocation experiment

[Run 46549384493, attempt 1](https://github.com/SunSi12138/SharpLink/actions/runs/46549384493)
tested `6bad7dd80892d6f4199ca894f4c4bbb1ce0395b6`, tree
`0134bb19f5c3bd883c1c8da142da33842652b026`, against the same frozen baseline.
Artifact ID is `15440552076`; the downloaded ZIP SHA256 is
`95007a05d60937682a42d365b5ac078f8ce165a46b3750ddb9d3295aad094d25`.
The pristine focused and full receipts again show **58/58** and
**2,312/2,312**, with zero failures and skips.

Runtime and allocation-harness sources are unchanged from the first complete
experiment. The intervening fixture change uses two distinct 4,096-byte value
types to exercise the real 1 MiB byte limit with less test memory. A 256-slot
segment costs 1,049,600 element-storage bytes and is rejected. With an empty
budget, exact 16/32/64/128-slot segments total 984,000 bytes and are admitted.
This change preserves the oversized-segment and full-budget rejection checks.

Every row in the earlier **Stable cases** table repeats exactly, including the
4,080 B/stream warm saving, the +144 B first-use cost, and the finite-cache
saturation result. The two less stable cases must retain both observations:

- `cold-cache-257` is `UNCHANGED` in this second run: all paired totals are
  5,232 bytes per arm, with seven new segments. The first run remains
  inconclusive; the second run does not retroactively remove that variation.
- `concurrent-16x257` remains `INCONCLUSIVE` for an exact process saving.
  Candidate totals are 65,872 bytes in all four pairs, while baseline totals
  are `[8421376, 8421712, 8421712, 8421712]`. All four candidate samples create
  zero segments in this run; the first run's one four-segment sample remains
  part of the evidence.

### Regular PR checks remain blocked

The first regular full-suite failures appeared at the documentation-only
`1bf57e7b` commit. They persisted after the smaller budget fixture (`6bad7dd8`)
and after an attempted finalizer-drain setup (`8cadca79`). The latter reused
the test file's existing `Collect()` helper before warmup, without changing
the zero-byte assertion, iteration counts or GC mode. It did not fix the
failure and has been reverted. `ReadOwnershipPipeReaderLifetimeTests.cs` is
restored to its baseline content; the final experiment diff does not modify
those tests.

The following completed checks are pinned to `8cadca79ba8bfb989d2bc2c718d4350d4255db34`:

| Check | Observed result |
| --- | --- |
| [PR Fast](https://github.com/SunSi12138/SharpLink/actions/runs/46551171072) | All jobs passed, including unit tests and the managed-allocation gate |
| [Hosting registration](https://github.com/SunSi12138/SharpLink/actions/runs/46551171301) | Full suite: 2,311 passed, 1 failed, 0 skipped |
| [Send-credit terminal](https://github.com/SunSi12138/SharpLink/actions/runs/46551171196) | First full suite: 2,311 passed, 1 failed, 0 skipped; subsequent full runs did not execute |
| [Generated stream snapshot](https://github.com/SunSi12138/SharpLink/actions/runs/46551171110) | Full suite: 2,311 passed, 1 failed, 0 skipped |
| [Send-credit lease race](https://github.com/SunSi12138/SharpLink/actions/runs/46551170969) | First full suite: 2,319 passed, 1 failed, 0 skipped, including eight overlay regressions; subsequent full runs did not execute |
| [Public API](https://github.com/SunSi12138/SharpLink/actions/runs/46551170946), [Package](https://github.com/SunSi12138/SharpLink/actions/runs/46551171436), [Trim/AOT](https://github.com/SunSi12138/SharpLink/actions/runs/46551171187) | Passed; Trim/AOT includes Linux, macOS and Windows jobs |

Hosting, terminal and generated-snapshot runs fail
`SuccessfulSuspensionsShouldNotAllocateAfterWarmup`; the lease-race run fails
`RegisteredConsumerSuspensionsShouldNotAllocateAfterWarmup`. Each measured
98,352 bytes against an expected zero. The new cache regressions pass in those
same reports. In the inspected failing reports, the first of the two allocation
tests fails and the later one passes; their reported test windows do not overlap
other tests. This observation does not identify the allocating code or establish
that the shared cache is unrelated.

### Independent counter investigation

Two diagnostic runs use an auxiliary branch based on `1bf57e7b`. Their four
diagnostic-only files are outside this PR; production sources and original
assertions are unchanged. Each run builds once, verifies unchanged unit-test
binaries throughout that run, preserves every passing and failing observation,
and runs both default settings and `DOTNET_gcConcurrent=0`.

- [Run 46550025856](https://github.com/SunSi12138/SharpLink/actions/runs/46550025856)
  uses direct test-assembly execution. All four focused observations (2/2 each)
  and four full observations (2,312/2,312 each) pass. This run does not reproduce
  the blocker.
- [Run 46551133155](https://github.com/SunSi12138/SharpLink/actions/runs/46551133155)
  uses the regular `dotnet test --project ... -c Release --no-build` entry point.
  All four focused observations pass. Of four full observations, the first
  default-setting run passes; both `DOTNET_gcConcurrent=0` runs and the second
  default-setting run fail the same successful-suspension assertion at 98,352
  bytes. The collector records `completed-with-observed-failures` and fails the
  workflow instead of selecting a passing repetition.

Both runs' explicit counter controls observe zero for empty windows and 88
bytes for an escaping 64-byte array, over 16 repetitions of each control per
mode. Ordered invocation of the large-value fixture and the original two
allocation tests also passes. The helper reports concurrent GC disabled in the
nonconcurrent setting; the `dotnet test` child itself is not instrumented to
report its effective GC mode. The two diagnostic runs have separate builds,
so binary identity is established within each run, not between them.

These observations do not support treating a background-GC setting change or
finalizer drain as a fix. They also do not establish a runtime counter defect,
a test-runner defect, or a production allocation regression as the root cause.
The next useful evidence is an allocation type/stack captured inside the
failing measurement window together with counter and collection state. Until
the failure is explained and the required checks pass, the PR remains a draft.
No thresholds are relaxed, assertions skipped, GC modes changed in regular
CI, or production performance improvements claimed from these diagnostics.

## Existing `ref` deserialization support

This experiment does not need a new codec API. The user correctly identified an
existing lower-level capability: SharpPack 2.0.0 provides
`Deserialize(in ReadOnlySequence<byte>, ref T? value, context)`.

SharpLink's `IRpcCodec<T>` currently exposes only
`T? Deserialize(in ReadOnlySequence<byte> buffer)`. Its SharpPack adapter starts
each call with `T? value = default` before invoking the `ref` overload, so the
caller cannot supply an existing message through this interface. SharpLink's
native DTO generator constructs a result; its generated SharpPack sidecars also
assign a new result even though the formatter signature has `scoped ref value`.

SharpPack's own generated mutable parameterless classes can reuse an existing
object. Its overwrite tests separately verify that parameterized-constructor
classes may be replaced. Arrays require matching length to reuse; lists may
reuse capacity without reusing all element objects; string decoding can still
allocate. `ref` permits replacement and does not promise identity or zero
allocation. `in` on the byte sequence only describes input passing. By-reference
parameters also cannot simply be added to an `async` reader method; an explicit
holder, borrowed-message contract or updated target result would be needed.

Future reuse work must additionally decide how missing fields reset, what state
is valid after a partial decode failure, and when the application permits the
next overwrite. It must not change the lifetime of values returned by ordinary
`IAsyncEnumerable<T>` silently.

Pinned primary references:

- [SharpLink codec contract](https://github.com/SunSi12138/SharpLink/blob/29e47081b638e880980748bbc3c969c4ffb662d2/src/SharpLink.Abstractions/IRpcCodec.cs)
- [SharpLink SharpPack adapter](https://github.com/SunSi12138/SharpLink/blob/29e47081b638e880980748bbc3c969c4ffb662d2/src/SharpLink.Serializer.SharpPack/SharpPackRpcCodec.cs)
- [SharpLink sidecar emitter](https://github.com/SunSi12138/SharpLink/blob/29e47081b638e880980748bbc3c969c4ffb662d2/src/SharpLink.Generator/RpcGenerator.SharpPackIntegration.Emitter.cs)
- [SharpPack 2.0.0 context overload](https://github.com/SunSi12138/SharpPack/blob/1c0af8f2f30e5b81a0150993934a4d3f4dde4798/src/SharpPack.Core/SharpPackSerializer.Context.cs)
- [SharpPack overwrite tests](https://github.com/SunSi12138/SharpPack/blob/1c0af8f2f30e5b81a0150993934a4d3f4dde4798/tests/SharpPack.Tests/OverwriteTest.cs)
- [C# parameter modifiers](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/keywords/method-parameters)
- [Collectible member/type semantics](https://learn.microsoft.com/en-us/dotnet/api/system.reflection.memberinfo.iscollectible?view=net-10.0)
