# Deterministic allocation gate

Issue #251 adds a hard managed-allocation regression gate for a small set of steady-state hot paths. The gate is intentionally not a throughput benchmark: it measures process-wide managed allocation with `GC.GetTotalAllocatedBytes(precise: true)` after warmup and enforces checked-in absolute budgets.

## Covered cases

- `rpc-add-sharedmemory-c1`: tiny unary RPC, one in-flight worker.
- `rpc-add-sharedmemory-c8`: the same RPC with eight concurrent workers on the steady-state client/session path.
- `rpc-oneway-sharedmemory-c1`: tiny OneWay send path, with the receiver's current asynchronous read pending before each send.
- `send-pump-idle-wake-balanced`: enqueue -> idle send-pump wake -> force-flush -> drain cycle.

Every case uses at least five independent samples. A sample is normalized only when every requested operation completes successfully. The gate checks both the median B/op and the min/max spread; missing/malformed budgets, runtime-major mismatch, unstable samples, empty filters, non-Release builds, and operation failures all fail closed. JSON is written on both pass and failure.

The OneWay receiver and ordinary send-pump idle/wake preconditions are bounded to five seconds and remain inside the measured operation. An empty setup flush starts the lazy send pump outside measurement. These constraints select the intended waiting path without changing workloads or allocation budgets; see [measurement boundaries and failure diagnostics](../../doc/allocation-gate.md).

## Running locally or in CI

```bash
dotnet restore test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release --no-restore
./eng/run-allocation-gate.sh
```

Harness self-tests can be run with:

```bash
dotnet run --project test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj \
  -c Release --no-build -- \
  --allocation-gate-self-test \
  --output artifacts/perf/allocation-gate-self-test.json
```

The server call-admission benchmark also has a fast smoke test that initializes its real TCP-backed
benchmark environment, acquires and releases one call slot, and cleans up without running the full
BenchmarkDotNet measurement suite. CI runs this after building the benchmark project:

```bash
dotnet run --project test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj \
  -c Release --no-build -- --server-call-admission-smoke-test
```

On the #999 study branch, real RPC benchmark setup calls `PrepareAsync` before the timed work.
Endpoint-selection cases prepare the full Ready set after their configured readiness gate.
`LocalProxyCreationBenchmarks` measures only `CreateProxy` on disconnected clients: static and
collectible registrations are set up before timing, and neither case connects or binds. The historical
`ProxyCacheBenchmarks.RepeatedGet_*` measured cache retrieval on the old API; those rows are not
an A/B baseline for the new creation benchmark. Measure cold Prepare separately if needed.

Run the same negative control as CI:

```bash
bash ./eng/run-allocation-negative-control.sh
```

It injects 2,048 B per `rpc-add-sharedmemory-c1` operation, more than the unchanged 1,450 B/op
budget even if the uninstrumented path's allocations fall to zero. The script succeeds only when the
harness exits with its failure status and a fresh, single-case report shows a median over the
checked-in budget with a complete, stable sample set. A crash or inconclusive measurement does not
prove the gate rejected the injection.

## Budget maintenance

`allocation-budgets.json` is an explicit contract, not a rolling baseline. Do not automatically rewrite it from CI output. A budget change must be reviewed like a production performance change and should include the gate JSON from the old and new code plus the reason the new ceiling is acceptable.

Use Linux Release builds and the repository-pinned SDK. Warmup, operation counts, concurrency and case definitions live in `AllocationGateRunner`; the JSON contains only the policy thresholds and sample count so a threshold change is obvious in review.

When the repository moves to a new .NET runtime major, the gate deliberately fails because `runtimeMajor` no longer matches. Re-run all cases on the new runtime, inspect at least five repeated CI executions, update the checked-in budgets in a dedicated PR, and retain before/after artifacts in the PR discussion. A runtime migration must not silently inherit the previous runtime's allocation budget.

Throughput and latency remain soft evidence in the existing performance workflows. They are not coupled to these deterministic allocation thresholds.

## Exact-head RPC allocation evidence

The separate [M01 evidence runner](../../doc/rpc-allocation-baseline.md) records generated TCP
Unary logical and drain windows, original Session identity, unmodified raw process counters,
and a delayed positive control. It never updates or replaces the regression budgets above.
