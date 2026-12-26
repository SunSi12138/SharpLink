# Dynamic cluster selection study

Run on an idle, multi-core host. Use a fresh file per run. The runner only writes a JSON document after all samples and fixture cleanup succeed.

```sh
dotnet build test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj -c Release -f net10.0
dotnet test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll \
  --cluster-study artifacts/perf/cluster-01.json 256 2
python3 eng/perf/cluster/report.py artifacts/perf/cluster-01.json
```

The last two arguments default to 256 operations per worker and two rounds. Use 64 and 1 for smoke only. For an external build root, substitute its DLL path. Each round uses a new dynamic client and four independent TCP loopback listeners in one process. The same generated non-cancellable Unary `IRpcAllocationBaseline.AddAsync` runs across all rows. The connection-scoped service encodes a route tag into the low bits of its result. The caller validates the key, route and delay marker, then counts replies in worker-local arrays. Within each node the two slots follow service activation order.

## Comparisons

- **PowerOfTwo** uses the default dynamic selector, which compares active calls per ready connection. Static endpoints also have this strategy. Both run the existing connection-level P2C in `EndpointSelectionKernel.SelectConnection`.
- **RoundRobin** uses the built-in atomic endpoint cursor. **SharedCursor** calls that same kernel through a custom selector, giving a matched callback control.
- **ProcessorCursor** calls the same kernel with cursors spaced 128 bytes apart, indexed by current processor modulo processor count. It preserves exclusions, with no global round-robin ordering or CPU pinning. Inspect `cursorIncrements` for actual use. A single nonzero bucket gives no evidence about contention across buckets.

Service preparation explicitly enables `BalancePreparedEndpoints`. Default pinned proxies, admission reservations, per-connection pending counts, logical invocation counters and production policy publication remain unchanged. The experiment varies endpoint selection only. The shared cursor comparison cannot establish a benefit from sharding lifecycle counters.

Each phase runs c8, c32 and c64 closed-loop workers. Even rounds reverse policy order. Each cell warms up with 32 calls per worker. Setup holds a wave of requests on all four nodes and triggers real pressure-driven expansion to two connections per node. A second explicit Prepare binds the expanded pool. Steady runs with eight sessions. Slow adds a 2 ms timer to every node 0 call. Removed drops that node via the resolver and requires the six surviving sessions. Recovered adds it back, verifies every policy excludes the new session before Prepare, then expands and prepares again. These transitions occur between samples. The run checks session identity, client/server call counts, reservations, pending admissions, cancellation tables, send queues and pump idle state outside the timed windows.

## Reading the table

The report checks all 48 rows per round, physical membership, route totals, cursor deltas, skew and normalized metrics. It rejects duplicate session IDs, negative cursor increments and p99 values exceeding the timed batch. Run `python3 -B eng/perf/cluster/test_report.py` to check the report logic with synthetic rows. It shows medians per cell, with paired percentage changes in throughput and p99 and absolute B/op changes against the named base. Peak counts overlapping client call intervals. Shards counts nonzero experimental cursor buckets. Skew divides the busiest count by the mean over eligible nodes or connections. Look at the raw node 0 share before interpreting skew in Slow.

QPS includes release of the worker gate through completion of the last worker. Nearest-rank p99 includes awaiting the RPC. Managed allocation spans the same logical batch using precise process totals, including scheduling, both peers and slow timers. It excludes histogram setup, sorting and subsequent drain checks. Finite batches, thread scheduling, random P2C sampling and timer granularity affect these results. Treat them as exploratory workload evidence only.
