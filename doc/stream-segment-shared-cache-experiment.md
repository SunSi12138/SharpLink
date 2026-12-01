# Experiment: reuse complete stream segments across calls

This is a follow-on experiment to [#1021](https://github.com/SunSi12138/SharpLink/pull/1021),
within the allocation work discussed in [#1001 P01](https://github.com/SunSi12138/SharpLink/issues/1001).
Its frozen control is `59c7ad57025e4058e15e40edf1f0412cf2d6f7a7`: the current
node-free instance segment recycler plus `dev@29e47081`. The original P01
historical workflow and its measurements are unchanged.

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
| Active | One dispatcher's SPSC data chain; `FreeNext` is null | Instance-free after consumer advances |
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

At creation of this document, CI evidence is pending. Numerical results will be
added only from the completed Actions artifact for the exact candidate commit.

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
