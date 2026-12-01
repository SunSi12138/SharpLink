# SharpPack explicit-owner ref decode experiment

Research fixture only, based on SharpLink `dev@29e47081b638e880980748bbc3c969c4ffb662d2`
(tree `34b197fa8b521735e1cd0c364a3b0d999af832f8`). The checked-in central package
lock selects SharpPack 2.0.0. The runtime, generator, and aggregate NuGet packages
name upstream commit `1c0af8f2f30e5b81a0150993934a4d3f4dde4798` in their nuspec.
No production library, generated RPC contract, stream queue, or public API changes.

```sh
dotnet build eng/sharppack-explicit-ref/Probe.csproj -c Release -p:EmitCompilerGeneratedFiles=true
dotnet eng/sharppack-explicit-ref/bin/Release/net10.0/SharpLink.UnitTests.dll verify
mkdir -p /tmp/sharppack-ref
for i in 1 2 3; do
  dotnet eng/sharppack-explicit-ref/bin/Release/net10.0/SharpLink.UnitTests.dll 30000 > "/tmp/sharppack-ref/run-$i.jsonl" || exit 1
done
python3 eng/sharppack-explicit-ref/score.py /tmp/sharppack-ref/run-*.jsonl
```

## What was tested

- The unchanged SharpLink adapter uses a fresh target for each normal decode.
  Here it uses an actual source-generated SharpPack 2.0.0 mutable DTO, with its
  normal wire shape, through an explicit adapter scope.
- The same prototype formatter is tested both through the unchanged
  fresh-target adapter and through SharpPack's synchronous `Deserialize(..., ref target, context)`
  on an exclusively caller-owned scratch slot. The fixture owns the exact formatter
  graph, has no shared DTO pool, and knows the shape is a sealed, trivial mutable
  class with a `List<int>` and a string. This does not grant safe reuse to arbitrary
  application callbacks, constructors, graphs, polymorphism, or formatters.
- Wire equivalence is checked against the stock adapter. Payloads truncated to
  **valid earlier schema lengths** (0 to 3 out of 4 fields) match the fresh result,
  instead of keeping previous data. The unsafe upstream ref call on a V2
  instance does retain V2-only fields after a V1 payload. A constructor-bound
  type replaces the root under ref. The actual generated SharpLink sidecar for a
  separate managed DTO also replaces both root and list under raw ref because
  the generator constructs a fresh value.
- Malformed member count, truncation, forbidden null, and trailing bytes fail with
  the existing `DataLoss` policy; a permitted null clears the slot. The scratch
  is unpublished until the full input is validated. On **every unsuccessful
  read**, the slot remains null and the old graph must be discarded. This is not
  transactional rollback for aliases: the tests intentionally demonstrate an
  old list can already be mutated at later-field failure, and the old root can
  already be overwritten on trailing bytes. Never publish that graph to a
  normal user-owned stream or expose stale aliases.
- A shared frozen context with eight independent caller-owned slots does not
  share DTOs or nested list storage. A copy of the fixture exercises the typed
  decoder with a collectible item type; the ALC is collected once its explicit
  context and typed storage go away. This is not a proof of production hot-swap.
  The ordinary dispatcher still delivers two distinct prefetched objects and
  the first reference remains valid after enumeration and disposal.
- Lists with old capacity greater than 1,024 are not reused on the next read.
  That is a warm retained-capacity policy for this fixture, not a limit on what a
  valid current DTO may hold. An absent or null list clears the field; subsequent
  messages need a new list. A plain unmanaged struct is measured separately
  using the original adapter and the package ref overload, without a pool.

## Expected observations and limits

Local Release on Debian 13/x64, SDK 10.0.115/runtime 10.0.15, work-station GC
with concurrent GC enabled and three default-JIT processes. Each process measures
four order-balanced 30,000-decode windows per implementation and cell after
2,048 warmups in each observation. Two additional tiering-disabled observations
are separate controls. Positive control is an escaping 37-byte array per
operation (64 measured bytes) and empty-loop thread allocation is zero. Retain
process-wide and thread-local bytes; do not subtract background noise or treat
the small process-only fluctuations as measured application allocation.
The stock and same-formatter-fresh thread values match:

| Decode locality | Fresh B/decode | Exclusive ref B/decode |
| --- | ---: | ---: |
| Same mutable scalar DTO (reference type) | 48 | 0 |
| 16-element list | 168 | 0 |
| 256-element list, contiguous | 1,128 | 0 |
| 256-element list, split input sequence | 1,160 | 32 |
| 256-element list and nonempty string | 1,176 | 48 |
| 2,048-element list above reuse cap | 8,296 | 8,248 |
| Alternating V1 and V2 with 16-element list | 108 | 60 |

Fragmented reads use SharpPack's existing segmented reader path; the cross-segment
`RentedBufferLease` is consistent with the remaining 32 bytes. Nonempty strings
still need new storage. Do not infer an allocation-free stream, item delivery,
throughput, p99, or gains for arbitrary user DTOs. For a typical unmanaged value
type, replaying the ref path does not create a useful object-pool win; copying
large values or reusing containers is a different optimization.

## Before considering a production API

Leave ordinary `IAsyncEnumerable<T>` unchanged: consumers may retain values, and
multiple items can already be decoded and queued before the first MoveNext. A
normal stream must never enqueue the same scratch target twice. Consider an
explicit borrowed-callback or caller-owned read API only for known compatible
formatter shapes, with a synchronous typed decode transition and a generation
owned codec graph. The borrow must end before the target is reused, and a C#
`scoped ref` does not by itself prevent reference aliases from escaping. If
decoding is delayed to the consumer, an encoded slice cannot outlive the
producer's PipeReader buffer; any owned buffering, extra copies, backpressure
credits and cancellation must be accounted for in end-to-end measurements. Prove
the end-to-end benefit (fragmented payloads, queue depth, error/retry, dynamic
generation drain, throughput/p99 and retained memory) before proposing such an API.
