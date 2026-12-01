# T03 send-pump paired evidence

This standalone probe exercises the actual `RpcSession` send pump with one
`LowLatency` session. `normal` frames traverse `FlushAndReleaseAsync`; `progress`
frames additionally traverse `DrainProgressQueueAsync`. Run both with `sync` and
`pending` transport flushes. It adds no production hook and changes no allocation
budget. The executable uses the existing `SharpLink.Benchmarks` friend-assembly
name and has no BenchmarkDotNet dependency.

## Scope and suspension oracle

The probe uses an artificial `PipeWriter` and one reusable immutable 23-byte
frame. Each operation waits for the real frame return, zero queued bytes, no live
transport source or completion publisher, and the send pump's next idle wait.
The frame is resubmitted only after that boundary. Construction, worker startup,
and warm-up are outside recorded sample windows.

The process intentionally has exactly one thread-pool worker. A pending flush
returns an incomplete `IValueTaskSource<FlushResult>`; its `OnCompleted` registers
the consumer and queues a reusable `IThreadPoolWorkItem` for completion. That work
cannot execute until the pump's current stack has returned, so both the inner
flush helper and the outer progress-drain helper really suspend. Completion is
never queued before registration. Source registrations, consumptions, completion
callbacks, flushes, and returned owners must all match the requested operation
count. The sync control must have zero source registrations/consumptions.

A reusable queued barrier observes physical idle after each operation. Its
scheduling, event wait, counter increments, clock reads, and all framework work
are included in raw process allocation and elapsed/CPU totals. No harness or
constant is subtracted. A latency array is preallocated; percentile sorting and
JSON serialization happen after each allocation window. Raw counter endpoints
and totals are retained in every sample. `--inject-bytes 512` allocates an extra
array per operation as a positive allocation control and checks that the full
injected payload appears in the raw process total.

This profile isolates relative helper allocation under deterministic pending
conditions. Its latency includes the artificial transport and scheduling barrier.
It is **not** production RPC throughput, transport, saturation, concurrent-pool,
or whole-stack 0GC certification. Any timing acceptance policy must be frozen
before measurement and applied to same-machine A/A and ABBA/BAAB samples; the
probe itself sets no timing or allocation threshold.

## Build the same probe against base and head

From the repository root, after building the target revision:

```bash
dotnet build eng/perf/1001-low-risk-followups/send-pump/SendPumpEvidence.csproj \
  -c Release -p:SharpLinkBin=/absolute/target/bin/Release/net10.0 \
  -o /absolute/evidence/probe-head
```

`SharpLinkBin` must contain `SharpLink.Runtime.dll`, `SharpLink.Abstractions.dll`,
`Microsoft.Extensions.Logging.Abstractions.dll`, and
`Microsoft.Extensions.DependencyInjection.Abstractions.dll`, plus the matching
`System.Diagnostics.DiagnosticSource.dll` used by the target runtime and logging
dependency. Keep that explicit DiagnosticSource reference when measuring net10
with dependencies built against DiagnosticSource 11; accepting an assembly
version conflict would change the target being measured. A built unit-test or
benchmark output directory contains the required runtime dependencies. Use a
different output directory for each revision, and check `runtimeAssemblyVersion`,
`runtimeAssemblySha256`, `helperBuilders`, and the supplied `revision` in the
report. The latter is a caller-supplied label, not proof of the binary identity.

Alternatively build through a selected project reference:

```bash
dotnet build eng/perf/1001-low-risk-followups/send-pump/SendPumpEvidence.csproj \
  -c Release \
  -p:SharpLinkRuntimeProject=/absolute/base/src/SharpLink.Runtime/SharpLink.Runtime.csproj \
  -o /absolute/evidence/probe-base
```

Keep the SDK, target framework, runtime patch, environment variables, CPU/OS,
configuration, and exact probe source identical for base and head. The repository
defaults this executable to `net10.0`. For a separate net11 build, pass **both**
target-framework properties so implicit restore and compilation select net11:

```bash
dotnet build eng/perf/1001-low-risk-followups/send-pump/SendPumpEvidence.csproj \
  -c Release -p:TargetFrameworks=net11.0 -p:TargetFramework=net11.0 \
  -p:SharpLinkBin=/absolute/evidence/runtime-net11 \
  -o /absolute/evidence/probe-net11
```

`SharpLinkBin` in this command must contain the **actual net11.0 builds** of
`SharpLink.Runtime.dll` and `SharpLink.Abstractions.dll`, together with their
matching dependencies. Record the source paths and binary hashes. In the
repository's current build setup, passing only `-p:TargetFramework=net11.0` left
implicit restore evaluating the default net10 assets; the verified build used
both properties above. SDK, target framework, runtime, and loaded Runtime DLL
hash are recorded automatically by the probe.

The separate December 1 net11 lifecycle smoke used .NET 11.0.0 and all four
normal/progress × sync/pending combinations, each with 256 warm-up and 256
measured operations. All four lifecycle receipts and exit codes succeeded.
Its records are `net11-smoke/summary.json` and the four individual JSON files in
the evidence bundle, with build output in `build-probe-net11-verified.log`.
This small functional smoke provides no net11 paired-performance qualification;
the net10 performance results keep their original binary identity.

## Run all four cases

Example for one case (invoke both binaries in the preselected A/A and ABBA/BAAB
order, preserving each output file):

```bash
dotnet /absolute/evidence/probe-head/SharpLink.Benchmarks.dll \
  --kind normal --mode pending --warmup 4096 --operations 10000 --samples 5 \
  --label head --revision FULL_COMMIT_SHA \
  --output /absolute/evidence/head-normal-pending-1.json
```

The four required combinations are `normal/sync`, `normal/pending`,
`progress/sync`, and `progress/pending`. Repeat an otherwise identical invocation
with `--inject-bytes 512` for the positive allocation control. Preserve first
failures and raw JSON. `lifecycleReceipt: PASS` only confirms operation counts,
single consumption, and physical drain for that sample; it does not assert zero
allocation or acceptable performance. A nonzero exit code invalidates the run.

## Serial paired runner

`run_paired.py` runs the four cases serially. For **each** case its fixed process
order is three base A/A observations, then ABBA, then BAAB, where A is base and B
is head. The default is 4096 warm-up operations followed by 20000 measured
operations and one sample per process: 44 fresh processes in total. Do not run
builds, tests, or another benchmark concurrently with this runner.

```bash
python3 eng/perf/1001-low-risk-followups/send-pump/run_paired.py \
  --base /absolute/evidence/probe-base/SharpLink.Benchmarks.dll \
  --head /absolute/evidence/probe-head/SharpLink.Benchmarks.dll \
  --base-revision BASE_FULL_COMMIT_SHA \
  --head-revision HEAD_FULL_COMMIT_SHA_OR_EXPLICIT_WORKTREE_LABEL \
  --policy /absolute/evidence/premeasurement-policy.json \
  --output /absolute/evidence/sendpump-paired-01
```

The output directory **must not exist**, even if it is empty. Use `--dotnet` to
select a host explicitly. `--warmup`, `--operations`, `--samples`, and
`--timeout-seconds` are configurable and recorded before the first process; do
not change them after inspecting results or silently replace a failed run. The
optional existing policy is copied byte for byte and hashed. The runner never
changes that policy or its thresholds, and does not evaluate them.

`plan.json` freezes every command, input binary SHA256, selected environment
variables, and the runner SHA256. Each process has its own directory containing
`command.json` (exact argument array), `stdout.txt`, `stderr.txt`, the probe's
`measurement.json` when the probe produced it, and `result.json` with its exit
code. A timeout kills the process and records its resulting exit code together
with the timeout explicitly. A process-start failure has a null exit code because
no process was launched. The first nonzero exit, missing/invalid
report, inconsistent lifecycle counter, changed environment, or unexpected
Runtime binary hash stops execution immediately. There is no retry. The failed
output, earlier samples, and a partial summary remain available.

`summary.json` keeps the raw metric values and their sample references. Its
paired base/head medians use only ABBA/BAAB observations; the A/A observations
are a separate group. It summarizes raw total allocation, B/op, elapsed time,
CPU time, P50/P95/P99, and operations/second. A/A relative range means
`(maximum - minimum) / median * 100`; relative changes/ranges are null when
their denominator is zero. If `--samples` exceeds one, aggregation is the median
of the emitted samples, with each process's sample references preserved.

No harness value is deducted, and no performance threshold is applied.
`executionState: COMPLETED` means all planned processes and lifecycle checks
finished; it is not a performance PASS. Apply the previously frozen acceptance
policy to these raw comparisons separately.
