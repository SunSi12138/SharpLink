# Generated empty collection decoding

SharpLink 4.0 generated managed codecs for `T[]`, `Memory<T>` and
`ReadOnlyMemory<T>` reuse `Array.Empty<T>()` when decoding an empty collection.
Repeated empty array decodes can return the same object. Repeated empty memory
results can consequently compare equal. Nonempty results own fresh storage.

## Implementation and scope

The [collection emitter](../src/SharpLink.Generator/RpcGenerator.CollectionCodecEmitter.cs)
reads a variable-length unsigned count marker. Zero is reserved for null and
one represents an empty collection. Larger markers encode the item count plus
one. The generated reader validates the count against the collection limit and
remaining payload, decodes each element and calls
[`RpcGeneratedCodecWire.EnsureFullyConsumed`](../src/SharpLink.Abstractions/RpcGeneratedCodecWire.cs)
before returning. Generated ABI 6 places this helper in
`SharpLink.Abstractions.Generated`.

Both memory shapes wrap the decoded array, including the shared zero-length
array. No pooled storage or leases are involved. `ImmutableArray<T>` has a
separate branch that returns `ImmutableArray<T>.Empty` for zero elements and
transfers the fresh backing array via `ImmutableCollectionsMarshal.AsImmutableArray`
for nonempty results. Built-in codecs, custom codecs and SharpPack adapters
can have their own representations and ownership rules.

## Preserved behavior and identity change

| Input or operation | Generated managed codec behavior |
| --- | --- |
| Reserved null marker, array | `null`, as before. |
| Reserved null marker, `Memory<T>` or `ReadOnlyMemory<T>` | `default`, as before. |
| Empty marker, array | A zero-length array from `Array.Empty<T>()`. |
| Empty marker, either memory shape | An array-backed empty value, still distinct from `default`. |
| Serializing default memory | The empty collection representation, as before. |
| Nonempty decode | A fresh exclusively owned array for each result. |
| Trailing bytes, truncated input or malformed count | The existing `DataLoss` validation remains. |
| Serialization and element encoding | Unchanged. |
| Repeated empty-result identity | Shared. `ReferenceEquals` and memory equality can differ from the previous fresh-array behavior. |

Using an empty array for the memory shapes is deliberate. Returning
`Memory<T>.Empty` or `default` directly would lose the existing distinction between
the empty marker's array-backed value and the reserved null marker's default
value. The tests check that distinction explicitly.

## Actual generated-code tests

The [integration tests](../test/SharpLink.IntegrationTests/GeneratedEmptyCollectionCodecTests.cs)
resolve real generated collection codecs from `SharpLinkRuntimeContext` and check
that the codecs belong to the test assembly. They exercise the following cases.

- Null, empty and default markers, including array-backed empty memory values.
- Complete-input validation for empty/null markers with trailing bytes, truncated
  count encoding and a declared item with no payload.
- Segmented nonempty input, distinct arrays across decodes, and results that
  remain valid after changing a previous result or clearing the input buffer.
- Actual compilation and round-trip of `List<Item[]>[][]` and corresponding
  `Memory<List<Item[]>[]>` / `ReadOnlyMemory<List<Item[]>[]>` shapes, where `Item` is
  the generated managed DTO `GeneratedEmptyCollectionItem`.
- Warmed allocation measurements of all six shapes below, using
  `GC.GetAllocatedBytesForCurrentThread`. Result references are retained in a
  generic sink during the loop. Setup, reporting and assertions are outside the
  measurement window.

## Final local validation — 2026-12-01

These historical results apply only to the original empty-collection change.
They provide no measurements or validation results for the 4.0 release.

The original follow-up to [#1001](https://github.com/SunSi12138/SharpLink/issues/1001)
used source synchronized with
[`dev@4efcf175`](https://github.com/SunSi12138/SharpLink/commit/4efcf175c0f19bf8b8c05316c1b5bee28a30d462),
which merged [#1007](https://github.com/SunSi12138/SharpLink/pull/1007).
That PR handled managed `ImmutableArray` backing transfer. The follow-up changed
only the three array-backed shapes named above and left the `ImmutableArray`
branch from #1007 intact.

The final local rerun after synchronizing #1007 used .NET 10.0.15. The
following suites passed with zero failures or skips.

| Validation | Passed / total |
| --- | ---: |
| Generated empty collection integration tests | 5 / 5 |
| Generator test suite | 297 / 297 |
| Upstream #1007 ImmutableArray integration tests | 3 / 3 |

Each allocation case warmed up for 4,096 calls and measured 8,192 calls on the
current thread. The final allocation receipts are in the allocation test's
`output` field in the structured TUnit report. The unchanged-product negative
control remains the historical run at
[`9a3b7bc1`](https://github.com/SunSi12138/SharpLink/commit/9a3b7bc13661857e093b9f523ee5548eaf11c100);
it has not been relabeled as a measurement of the later upstream revision.

| Generated managed shape | Final local candidate: total bytes / 8,192 decodes | Directly measured original baseline |
| --- | ---: | --- |
| `Item[]` | 0 B | 196,608 B / 8,192 = **24 B/decode** |
| `Memory<Item>` | 0 B | Not measured by the negative-control receipt. |
| `ReadOnlyMemory<Item>` | 0 B | Not measured by the negative-control receipt. |
| `List<Item[]>[][]` | 0 B | Not measured by the negative-control receipt. |
| `Memory<List<Item[]>[]>` | 0 B | Not measured by the negative-control receipt. |
| `ReadOnlyMemory<List<Item[]>[]>` | 0 B | Not measured by the negative-control receipt. |

Running the new allocation assertion against unchanged baseline production code
failed on the first `Item[]` case with 196,608 allocated bytes. This is a useful
negative control: the assertion detects the specific removed allocation. The
test stops on that failure, so the receipt does **not** provide a baseline number
for the remaining five shapes.

The accompanying local work evidence contains:

- `evidence/tests/final-empty/SharpLink.IntegrationTests-linux-net10.0.tunit-report.json`,
  including the six allocation receipts; `evidence/tests-final-empty.log` records
  the final run summary.
- `evidence/tests/final-generator/SharpLink.Generator.Tests-linux-net10.0.tunit-report.json`
  and `evidence/tests-final-generator.log`.
- `evidence/tests/final-immutable/SharpLink.IntegrationTests-linux-net10.0.tunit-report.json`
  and `evidence/tests-final-immutable.log`.
- `evidence/tests-base-empty-negative.log`, the historical negative control.
- `evidence/unit-failure-comparison-final.json` and `.md`, the final semantic and
  full-unit receipt audit; the earlier comparison files remain preserved.

The final complete unit suite reports 2,292 passed and 28 failed out of 2,320,
with zero skips. All 2,299 shared test IDs retain the original baseline status;
the 21 added SendPump/SharedMemory unit cases pass. The same 28 environment-bound
failures have identical normalized failure blocks and full structured exception
stacks. The full unit run remains **Failed**. The focused successes above do not
reclassify that result. These are local receipts, not published GitHub Actions
results, and no final candidate commit SHA is asserted here.

## Qualification boundary

The measurements establish the stated warmed component behavior, not whole-RPC
zero allocation, cold first-use cost, throughput or P99 nonregression. They do not
independently establish collectible-assembly unload qualification.

The result qualifies this narrow empty-collection change in the stated local
tests. It does not complete the broader #1001 acceptance list.
