# M01: exact process-wide RPC allocation baseline

This is an evidence runner for [#1001 (M01)](https://github.com/SunSi12138/SharpLink/issues/1001),
not a replacement for the [existing regression allocation gate](allocation-gate.md).
It does not change any budget. A valid baseline can report a nonzero allocation rate.

## Repeatable measurements

Use a clean checkout, the SDK in `global.json`, and a quiet Linux x64 machine. Run each profile
in a fresh process. This initial matrix uses .NET 10 JIT, Balanced runtime profile, one prepared
physical TCP loopback Session, and static generated non-idempotent Unary with two `int` arguments
and one `int` result. Neither peer enables a retry policy, custom admission, compression,
interceptors, caller cancellation, or Activity listeners. Meter is off by default. The regular server capacity permit
still applies. There is no allocating payload object or per-call workload delegate.

```bash
eng/run-rpc-allocation-baseline.sh /tmp/m01-sync-timed --profile sync-timed
eng/run-rpc-allocation-baseline.sh /tmp/m01-pending-timed --profile pending-timed
eng/run-rpc-allocation-baseline.sh /tmp/m01-sync-untimed --profile sync-untimed
```

### Meter-enabled receipt and strict zero

Run the same physical and logical workload with the real SharpLink Meter enabled:

```bash
eng/run-rpc-allocation-baseline.sh /tmp/m01-meter-sync --profile sync-timed --meter on --concurrency 8
eng/run-rpc-allocation-baseline.sh /tmp/m01-meter-zero --profile sync-timed --meter on --concurrency 8 --require-zero
```

The listener attaches after Prepare and subscribes to every instrument of the exact SharpLink
Meter instance. Its callback uses preallocated counters and validates successful call metrics
on each peer (started/completed, both active deltas, duration), the registered numeric tag
values and reference identities, one physical attempt per logical RPC, and no unexpected
failure/retry/abandonment. All non-call instruments are enabled; observable instruments
are not polled. No exporter, aggregation provider or Activity listener is installed. The
schema-v2 report identifies Meter mode and preserves per-window meter receipts. Meter Off
requires the same sources to be disabled and zero witnessed call measurements. Invalid
counts or tags invalidate the receipt even if raw allocation is zero.

The existing exact whole-process zero predicate applies unchanged to either mode.
The automated matrix checks receipts; the strict opt-in `--require-zero` returns failure
for both FAIL and INCONCLUSIVE, without subtracting harness or Meter Off bytes. The
separate all-push allocation gate enforces zero raw bytes for warmed metric emission,
not for the entire RPC. Do not turn a nonzero pending or synchronous RPC baseline into a
zero-allocation claim. Compare timing only with a separately controlled performance study:
the witness itself adds synchronous callback work.

Timed profiles use the client builder's recommended 30-second deadline; untimed explicitly
disables it. `--concurrency 1` is a separate comparison, not part of a c8 result. Default counts
are 8 workers × 4,096 and × 16,384 calls per sample, with three repeats at each size. The evidence
directory contains exact commit/tree, SDK, platform, CPU, binary digest, build log, run log, plus
the runtime patch, GC mode, profile and every raw measurement in `samples.json`. Preserve files
even if the command fails. Do not relabel artifacts from another SHA, profile or runner.

| Checkpoint | What is known at this checkpoint |
| --- | --- |
| Start | One live prepared Session on both peers; warm persistent workers parked; no outstanding owners. |
| Logical | All requested values returned correctly, all benchmark workers have registered their next wait. |
| Drained | Same original Session on both peers; client logical call, pending and admission owners empty; server permit/admission/cancellation owners empty; both send pumps empty and idle after writer return. |

The pending handler uses one reusable source and work item per worker slot and releases it only
after completion publication has exited and the consumer has taken its result. A pending sample
is valid only when its number of handler registrations, completed publications and consumed
values all match its successful RPC count. A synchronous sample must have none of those
handler suspensions; client waiting is recorded separately. A timeout, incorrect result,
short sample, connection replacement, or non-drained observed owner invalidates the receipt.
Teardown is outside the measurement and cannot be used to make a stopped connection appear drained.

Count allocation without tracing, across all threads, in both the logical window and its
remaining observed physical tail. Divide the **total** byte delta by successful RPCs for each
valid RPC sample, not by requested calls, and keep the unrounded bytes and counts. A no-RPC
control exercises the same warmed workers and boundary coordination; the deliberate positive
control allocates a kept-alive 512-byte array payload per operation **after** the logical read
and must register at least 512 bytes per operation in the tail. The object/array overhead
is in the recorded bytes too. Neither control is subtracted. `--require-zero` uses exact raw
zero in every RPC and harness sample and must reject the injection through the same zero
predicate. Nonzero no-RPC allocation makes a strict zero claim **INCONCLUSIVE**, not an estimate
to subtract. Normal receipt **PASS** means the data and the positive control are valid, not that
RPC allocation is zero.

## Diagnostic stacks, separately

For sampled allocation attribution, install `dotnet-trace` and record its version. Run a separate
diagnostic process with the same Release binaries and profile:

```bash
dotnet-trace collect --profile gc-verbose --providers SharpLink-M01-Allocation \
  --output /tmp/m01-sync-timed.nettrace -- \
  dotnet test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll \
  --rpc-allocation-baseline --profile sync-timed --trace-only \
  --output /tmp/m01-sync-timed-trace.json
```

Compare stacks **within the corresponding Start/Logical/Drained markers**, using the no-RPC
controls to identify worker/coordinator sites. Check stacks in the generated Stub and proxy,
client owner, server admission and dispatch, transport/runtime, and post-result cleanup.
The allocation tick stream is sampled: it can identify an observed site, not assign that
site the entire reported interval or prove no other site allocated. Do not put trace numbers
in the baseline or infer per-component exact bytes by subtracting cross-run totals.

## Boundaries

The current fixture is the first controlled profile, not a full qualification matrix:
it does not force steady send/receive backpressure, cover feature combinations, instrument
the exact instant a TCP receive segment is advanced, or produce independently exact
client/server totals. The physical boundary proves the enumerated owners and writer return,
not that an application exporter or all runtime work has gone idle. Capture traces and add
explicit owner observations in further profiles where required. Ordinary object/string payloads,
streams, middleware, retry, cancellation outcomes, shared memory, and AOT retain their separate
qualifications. No result from this fixture establishes a repository-wide 0GC claim.
