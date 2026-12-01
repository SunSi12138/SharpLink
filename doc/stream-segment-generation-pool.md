# Generation-owned stream segment reuse

This builds on the dispatcher-local [segment recycler](stream-segment-recycling.md).
It supersedes the process-static pool in [experiment #1026](https://github.com/SunSi12138/SharpLink/pull/1026);
it does not adopt that experiment's fixture or alter stream message ownership.

A dispatcher still has its own first segment and free chain. Cross-call storage is considered
only when a stream would otherwise allocate another segment. A burst that already fits
in its dispatcher does not access the shared cache. After a large stream physically
returns, it still shrinks to the original small capacity; detached segments can re-enter
the owning generation's cache instead of being repeatedly allocated. Capacity, byte credit,
ordering, wire format, and `IAsyncEnumerable<T>` semantics do not change. Small value payloads
stay inline in `T[]`; this never rents individual payloads or overwrites a delivered DTO.

## Ownership and fallback

The Runtime Context owns the shared byte/count budget. A scope belongs to the exact manifest
registration selected for the invocation, and its buckets distinguish exact closed CLR
types and capacities. Built-in, noncollectible storage can use the owning context's stable
scope where the call is not tied to a collectible registration. Unknown ownership does not
authorize retaining collectible types. No process-static global type map owns pool entries.
No codec instance or latest registration lookup determines where an item returns.

Producer/consumer work is not performed under the pool lock. The dispatcher can detach
and clear its segments only after its existing physical return checks succeed. Idle
segments must hold neither user references nor outstanding byte credit. Failed owner
release cannot publish the pending chain. A successful generation retirement seals its
scope, detaches idle typed buckets, and releases quota. Late returns are accepted only by
their captured original scope, and discarded if it has already sealed. Dispatcher reuse
must not retain a reference to the retired scope. Failed admission and oversized segments
fall back without changing the already-negotiated flow-control limits.

## Qualification

The experiment's approximately 4 KiB per warmed test stream applied to repeated groups
of 257 buffered small-value items. It showed neither a general per-item allocation
saving nor an end-to-end latency improvement. Production qualification requires:

- Real TCP generated calls with SharpPack, both a consumer that keeps up and one that
  intentionally allows backlog. Report peak buffered items, scoped rents/returns, and
  process-wide B/stream and B/item separately, along with CPU, throughput and P99. Report
  cold setup, short/held streams, saturated contention and retained storage after drain.
- Real collectible plugin payloads with cache hits before replacement, a still-live old
  call during replacement, and independent new-generation traffic on the same session.
  Verify retirement drains the scope, old ALC collection, and continued sibling traffic.
- Keep regular allocation tests and CI settings unchanged. A discrepancy in the existing
  read-ownership allocation tests requires negative controls and allocation attribution;
  a passing focused run alone does not resolve a failing ordinary workflow.

This implementation is guarded internally until the real-workload and lifetime evidence
qualifies default activation.
