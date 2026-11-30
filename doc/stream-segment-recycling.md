# P01: node-free recycling of stream buffer segments

This change replaces only the instance `_freeSegments` container in
`PooledAsyncStreamDispatcher<T>`. The reviewed baseline is
[`dev@008489317b8e1744440845c32dc329176043d140`](https://github.com/SunSi12138/SharpLink/commit/008489317b8e1744440845c32dc329176043d140).
It implements one part of [#1001 P01](https://github.com/SunSi12138/SharpLink/issues/1001),
following the cleanup-before-retention boundary used by
[#1010](https://github.com/SunSi12138/SharpLink/pull/1010)
(merge `1d719095eb6d777708481b47e476cc36f93b71e2`).

#1010's reported 32.21 B/RPC reduction belongs to its server cancellation-state pool,
bare-metal Windows runner, single TCP connection, 32 in flight, and 256 B workload. It is
not an estimate or result for this stream change. The static
dispatcher pool still uses `ConcurrentStack<PooledAsyncStreamDispatcher<T>>` and can
allocate a node on physical return. Segment creation, growth, shrink-to-16 replacement,
codec/payload materialization, pending continuations, and exceptional paths also retain
their existing costs. No whole-stream or end-to-end zero-allocation claim follows from
removing segment-container nodes.

## Choice of container

The stream producer takes free segments when its current segment fills. The stream consumer
returns a segment only after advancing to its successor. The free-container roles therefore
run in the opposite direction to the data queue. Disposal and local-abort retirement can
take over the consumer role under the existing lifecycle protocol; these are logical roles,
not permanent managed-thread identities.

| Choice | Synchronization and storage | Compatibility with this narrow change |
| --- | --- | --- |
| Fixed SPSC ring of segment references | Release/acquire cursors and a reference array; no per-transfer node after preparation | Possible, but naturally FIFO. A full-ring policy and exact maximum segment count must be justified. Dropping free entries, changing capacity accounting, or allocating a larger ring would alter the old retention/allocation behavior. `ShrinkThreshold` is not a hard live-segment limit. |
| Growable SPSC container | Can avoid linked wrapper nodes, but needs capacity growth and safe storage publication | Introduces a second growth/reclamation protocol alongside the existing segmented buffer. It is more code and requires separate proof and evidence. |
| Intrusive CAS stack | A `FreeNext` field in each segment; atomic head operations | Can preserve LIFO, but requires a specialized role and reuse proof. Strictly one popper and one pusher can prevent the usual ABA scenario; SPSC alone should not be cited as either a proof of failure or a blanket guarantee for lifecycle extensions. An MPMC Treiber stack with recyclable nodes would need additional ABA protection. |
| **Intrusive stack with an instance-local `Lock`** | One head, one `FreeNext` reference per segment, a short gate around pointer changes | **Selected.** Preserves LIFO, has no wrapper nodes or container growth, and has an explicit linearization boundary without versioned heads or a second bounded-store policy. It adds no global lock. |

The selected gate protects only the head and free links. It does not cover decoding, copying
items, clearing arrays, `Next`/`Published` data publication, credit callbacks, abandonment,
terminal publication, or physical-owner disposal. It is entered only on a segment handoff,
not once per item. The lock object is constructed once per dispatcher, replacing the old
per-instance collection object; each created segment gains one managed reference field.
The exact retained-byte tradeoff and contention cost are runtime-dependent measurements.
The additional segment reference also changes the cold footprint of each newly created
segment, including the replacement 16-slot segment after an over-256 return. A warmed
recycling loop cannot hide this lifecycle cost; an over-threshold shrink workload must
be reported separately. Do not assume an exact per-object byte increase from field size
without checking the tested runtime's layout and alignment.
First contention may also initialize runtime synchronization resources, so a warmed
container result does not establish a zero-allocation cold or first-contention result.

## Minimal implementation

The production change remains in `PooledAsyncStreamDispatcher.cs`:

1. Replace the instance `ConcurrentStack<BufferSegment>` with a nullable head and an
   instance-local `Lock`.
2. Add `BufferSegment.FreeNext`, separate from the existing active-chain `Next`.
3. Replace the producer's `TryPop` with `TakeFreeSegment` and the consumer's `Push` with
   `ReturnFreeSegment`.
4. Traverse `FreeNext` directly during quiescent return cleanup and reference inspection;
   unlink the discarded chain on shrink. No iterator object is created.

The critical pointer operations are:

```csharp
private BufferSegment? TakeFreeSegment()
{
    lock (_freeSegmentsGate)
    {
        var segment = _freeSegments;
        if (segment is not null)
        {
            _freeSegments = segment.FreeNext;
            segment.FreeNext = null;
        }
        return segment;
    }
}

private void ReturnFreeSegment(BufferSegment segment)
{
    lock (_freeSegmentsGate)
    {
        segment.FreeNext = _freeSegments;
        _freeSegments = segment;
    }
}
```

There is no new segment count, per-segment state flag, free-list capacity, or public API.
The `FreeNext = null` on take is necessary: a live segment must not retain or mutate the
idle chain through a stale free link. Reusing the data `Next` field for both chains would
make the ownership argument less explicit and is deliberately avoided.

## Ownership and publication proof

### Invariants

The proof assumes the dispatcher's existing single-producer/single-consumer usage contract.
The free-list lock does not turn the item buffer into an MPMC queue or make overlapping
application calls to `MoveNextAsync` and `DisposeAsync` a newly supported API pattern.

Each segment is in one of four ownership states:

| State | Who may act on the segment |
| --- | --- |
| Active data chain | Producer writes the tail; the sole consumer reads published entries and advances the head. |
| Consumer-owned handoff | The consumer has moved to the successor and is resetting the exhausted predecessor before putting it on the free chain. |
| Free chain | The dispatcher owns the segment through `_freeSegments` and `FreeNext`; no producer or consumer owns its item slots. |
| Producer-owned handoff | `TakeFreeSegment` has detached it and cleared `FreeNext`; the producer may publish it as the next active tail. |

An active segment has `FreeNext == null`. A free segment has `Next == null` and
`Published == 0`; every consumed reference-containing item slot and encoded-byte slot was
already cleared. The free chain has no duplicate node or cycle. The `_firstSegment` field
is a retained lease-start anchor, not an additional independent segment owner; cleanup
resets it to the surviving active segment.

### Consumer to free chain

The consumer crosses a segment only when its index equals that segment's length and an
acquire read observes a non-null successor in `Next`. The producer publishes `Next` only
after choosing that successor and never writes another item into the exhausted predecessor.
The consumer sets `_consumerSegment` to the successor, resets its index, and clears the
predecessor's `Next` and `Published` before entering `ReturnFreeSegment`.

Under the gate, it links the predecessor to the current head and makes it the new head.
The head assignment is the push linearization point. A competing take cannot see a
partially installed link, and lock release/acquire publishes the prior segment reset to
the taker. The old consumer does not access that predecessor after returning it. Since
the consumer cursor has already advanced, ordinary consumption cannot return it twice.
Any later return of the same segment requires an intervening producer take and a complete
new pass through that segment.

### Free chain to producer

Under the same gate, the producer reads the head, advances the head to its `FreeNext`,
and clears the detached node's `FreeNext` before returning it. Removing the head is the
pop linearization point. No competing operation can retain a stale head across this
critical section or rent the same node twice. The producer then publishes the segment
using the unchanged release write to the predecessor's data `Next` and the existing
`Items`/`EncodedByteCounts`/`Published` ordering.

Every push inserts at the head and every successful take removes that head, so the old
LIFO selection is preserved. The sequence of observed free-list operations determines
which segment is reused. A racing push that occurs after an empty take can still cause
the existing allocation fallback; this race already existed with `ConcurrentStack`.

### Terminal drains and return to the dispatcher pool

The free-list gate is not a lifetime gate. The existing state machine continues to decide
when drain and cleanup may run:

- `DisposeAsync` moves the observed generation from Active to Disposing once. Bound
  dispatch state closes before disposal waits for already-acquired dispatches to drain.
  `FinishDisposeAsync` then drains through the same `TryDequeueCore`, so segment handoff
  follows the same code as successful consumption.
- A winning local abort excludes new user-visible deliveries through the existing
  `LocalAbortClaimed`/`LocalAbortDelivery` arbitration. Its one-shot buffer retirement
  waits for an in-progress publication and uses `TryDequeueCore`. The captured local-abort
  retention lease prevents physical return until the owner's dispatch-drain/retirement
  sequence releases it. Consumer disposal may participate in the same one-shot drain.
- Return requires completed, disposed, disposal finalized for the exact generation,
  empty buffer, zero producer and waiting-consumer owners, no unconsumed waiter token,
  and a bound dispatch state that is detached and has no active dispatches. The
  Disposing-to-inactive CAS admits only one return winner. Its second owner check closes
  the acquire-versus-return window, restoring Disposing and retrying if an owner raced in.
- `_consumerOperations` specifically protects a pending `MoveNextAsync` and its resumed
  continuation. Synchronous buffered delivery relies on the existing single-consumer
  contract and local-abort delivery arbitration; it would be incorrect to describe this
  counter as tracking every synchronous read.

Only after those return conditions and the post-CAS check does cleanup traverse the free
chain without taking the handoff gate. At that boundary, no authorized operation can
push or take a segment. A delayed previous-generation operation cannot clear the new
generation's list. This is the same quiescence boundary that already protected the active
segment, array clearing, codec and callback clearing, and capacity reset.

After cleanup, the original order remains: reset wait-source references, detach
`_physicalOwner`, dispose that owner, then attempt static dispatcher-pool retention under
the existing 1,024 limit. An owner cleanup exception still prevents static pool insertion;
the segment lock neither catches it nor moves owner cleanup into a critical section.

## Preserved behavior

| Behavior | Preserved rule |
| --- | --- |
| Initial capacity | 16 item slots and 16 encoded-byte slots. |
| Growth | Use a recycled segment first; otherwise execute the original doubling/remaining-to-256 calculation and increment `_totalCapacity` only for a new segment. |
| Buffer admission | The existing 4,096 buffered-element limit and failure/credit handling remain unchanged. |
| Retention | All existing free segments remain available during the lease; no new free-list cap or full-container discard path. |
| Shrink | Only physical return with `_totalCapacity > 256` drops the old segments and creates a fresh 16-slot first segment. Exactly 256 remains retained. |
| Cleanup below threshold | Clear reference-containing item arrays, encoded-byte arrays, `Published`, and active `Next` on the surviving active segment and every free segment. Preserve free-list order. |
| Credit | Successful delivery and discard continue to clear and account for each encoded-byte count once. Free-list push/pop does not call a credit callback. |
| Failure and cancellation | Existing terminal selection, delivery arbitration, drain ordering, and exception behavior stay in place. |
| Physical ownership | No logical completion, empty free list, or successful pop grants permission to return the dispatcher early. |

## Regression obligations

Existing dispatcher tests remain part of the gate, including stale-generation acquisition,
return precheck/CAS races, waiting-consumer ownership, terminal publication, asynchronous
abandonment, registration retention, collectible continuation cleanup, overflow, and
long-stream/concurrent delivery. Existing reflection helpers that inspected a
`ConcurrentStack` are updated to inspect the intrusive chain; their assertions are retained.

The added segment-specific controls must establish these properties at deterministic
quiescent checkpoints:

- The initial boundary, multiple segment boundaries, and repeated reuse preserve item
  order and exact encoded-byte totals. Live and free segment sets are disjoint, free
  nodes are unique, and a segment removed from the free list has a null `FreeNext`.
- Reuse is LIFO and does not increase `_totalCapacity` when a free segment is available.
- Below-threshold and exactly-at-threshold leases retain their existing capacity;
  over-threshold return shrinks to 16 and detaches the discarded chain.
- Reference payloads, every encoded-byte slot, and data-chain links are cleared before
  retention. Re-renting the same instance does not reveal old payload or credit state.
- Concurrent production and consumption cross many segment boundaries without missing
  or duplicate values, reuse of an actively owned segment, or credit count drift.
- Disposal/local abort after multi-segment buffering preserves once-only drain and
  physical-owner release. Existing old-lease and late-producer tests still pass.

These are correctness controls, not allocation or throughput results. Allocation evidence
must identify exact source SHA, runtime, runner, completed operations and physical return
boundary separately; source inspection alone establishes only that the new container has
no explicit node/iterator construction on take, return, or quiescent traversal.

## Reproducible allocation comparison

The [allocation evidence procedure](../eng/stream-segment-allocation/README.md) defines
the exact A/A and alternating A/B comparisons, raw process and thread allocation windows,
positive allocation control, retained/cold/shrink cases, source and binary identities,
and the separate requirements for any future transport/RPC result. The
`Stream Segment Pool` GitHub Actions workflow first runs the pristine candidate's focused
and full unit suites, then builds both source snapshots with the same measurement-only
counter overlay. Its raw artifacts distinguish the instrumented allocation evidence from
the unmodified correctness binaries.

## Source anchors

- [Baseline dispatcher and free-stack use](https://github.com/SunSi12138/SharpLink/blob/008489317b8e1744440845c32dc329176043d140/src/SharpLink.Runtime/PooledAsyncStreamDispatcher.cs)
- [Baseline terminal-publication handshake](https://github.com/SunSi12138/SharpLink/blob/008489317b8e1744440845c32dc329176043d140/src/SharpLink.Runtime/PooledAsyncStreamDispatcher.Terminal.cs)
- [Baseline StreamManager dispatch ownership](https://github.com/SunSi12138/SharpLink/blob/008489317b8e1744440845c32dc329176043d140/src/SharpLink.Runtime/StreamManager.cs)
- [Baseline client cancellation drain and retirement](https://github.com/SunSi12138/SharpLink/blob/008489317b8e1744440845c32dc329176043d140/src/SharpLink.Client/ClientConnection.cs)
- [Existing dispatcher regression tests](https://github.com/SunSi12138/SharpLink/blob/008489317b8e1744440845c32dc329176043d140/test/SharpLink.UnitTests/Runtime/PooledAsyncStreamDispatcherTests.cs)
- [.NET 10 ConcurrentStack implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Collections.Concurrent/src/System/Collections/Concurrent/ConcurrentStack.cs)
