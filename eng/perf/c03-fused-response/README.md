# C03 fused response owner experiment (not a merge qualification)

A: dev at `48c621b6f1fa30dd0795160cce4d550ca41bab1b`. B: this branch.
Prior independent detached pooling experiment `262db1ea` stopped at first AB: 489.423 to
455.994 B/RPC, CPU +5.38%; do not rerun or reclassify it.

Hypothesis: avoid the separate observer and the outer Task by making the existing
ServerCallCancellationState the sole consumer of the existing pooled response continuation.
This candidate keeps that inner response and its error/deadline/backpressure/physical cleanup
code unchanged. No extra await is added beyond stock. The outer launch returns synchronously
only for read-loop-originated ordinary uncompressed, unqueued, non-cooperative payload Unary
with a genuinely pending invocation and no module drain token. Direct awaited dispatch,
other shapes, admission, compressed decode, and synchronous handler paths remain on the
original entry semantics.

The callback flows ExecutionContext at the old outer await boundary, after the call-context
push exits. Transfer the original binding Use and request scope before registration; the
outer finally sees empty owners. Consume completed sources too. Retain the state until both
physical cleanup and result/binding/scope consumption are complete, regardless of order.
Physical cleanup, cancellation registrations, execution lease and permit release are not
delayed by that join; only pool publication is delayed. An exceptional cleanup never sets
the physical-finished bit. A cached delegate avoids a separate observer rent/return. No
per-RPC counter was added. State footprint increases and pool misses remain possible;
the join adds atomic operations. Neither zero allocation nor unchanged CPU is assumed.

The test fixture retains its awaited default. Dedicated tests explicitly launch the
production detached path and verify normal/error response, expired noncooperative deadline,
response backpressure, scope isolation, binding Users and original counters. They also
exercise both completion orders with an already captured external use.

## Experiment

```sh
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj -c Release
python3 eng/perf/c03-fused-response/run.py --output /tmp/c03-fused-c8
```

Reuse M01 handler registration/publication/consumption proof and process-wide precise byte
counter; require both sides' resource drain plus existing binding-table Snapshot().Users==0
in both arms. Overlay **only** the identical timed runner and drain fixture on A. Do not
compare absolute numbers across the older experiment (its drain boundary did not include
binding users). Separate Release binaries, raw receipts, build/SDK logs and digests retained.
A/A first; allocation spread <=8 B/RPC, QPS and CPU within 3%. Then AB and reversed BA,
each pending pair strictly >24 B/RPC saving, QPS >=97%, CPU <=103%. If pending passes,
repeat the same decision sequence for sync-timed, allowing <=8 B/RPC allocation increase.
First failure stops, no resampling. These are preliminary discrimination bands, not
permission to merge a repeatable regression. The hosted runner is directional only.

The receipt includes the original exact binding borrower exit, but does not observe every
instruction of the final return-to-pool callback. Null logger scope disposal and the final
join may finish immediately after that boundary; separately qualify exact physical tail
and allocation attribution before claiming strict zero. Full integration, AOT/Trim,
latency, sustained concurrency/resident footprint and production-equivalent CPU/QPS
comparison remain required. No API, ABI, wire change, budget modification, or merge.

Status at creation: source candidate, CI to determine build/behavior/paired evidence.
