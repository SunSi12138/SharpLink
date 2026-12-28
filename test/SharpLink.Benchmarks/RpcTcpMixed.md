# TCP Unary and server streaming

Run from the repository root. The benchmark starts a separate loopback server
for each cell. A single client holds a fixed pool of prepared TCP connections.
The matrix runs only when explicitly requested.

```sh
dotnet build test/SharpLink.Benchmarks -c Release
dotnet run --project test/SharpLink.Benchmarks -c Release --no-build -- --rpc-tcp-mixed --smoke --connections 4
dotnet run --project test/SharpLink.Benchmarks -c Release --no-build -- --rpc-tcp-mixed --mode mixed --concurrency 32 --connections 4 --warmup-ms 2000 --duration-ms 30000
dotnet run --project test/SharpLink.Benchmarks -c Release --no-build -- --rpc-tcp-mixed --matrix
```

A single cell defaults to one connection, 16 concurrent workers and mixed traffic.
`--matrix` replaces the three cell selectors and covers all 18 combinations of
`--connections 1|4`, `--concurrency 16|32|64` and `--mode unary|streaming|mixed`.
Both forms accept either of the following measurement modes.

- Timed runs default to 1,000 ms of warmup and 10,000 ms of measurement.
  Each duration accepts 1 through 3,600,000 ms. Give every worker enough time
  to start. The common deadline stops new calls, then all outstanding calls finish.
- `--smoke` runs four warmup calls and 16 checked calls per worker. Use this
  for correctness, since short runs give unstable throughput and tail estimates.

Each worker issues one call at a time. Mixed cells assign half the workers to
each method and report the actual completion mix. Unary echoes a unique 64-bit
key. Each download must produce exactly 16 ordered 64-bit values derived from
its key. The service uses the server call context to count calls by physical
connection. The client balances prepared calls across the pool. Each connection
must carry traffic during measurement.

## Reading the JSON lines

Each successful cell emits one `rpc-tcp-mixed-v1` object on stdout. The process
exits with an error on a bad result, idle worker, mismatched handler count,
connection replacement, dropped frame, failed drain or timeout. A complete
matrix requires exit code zero and 18 rows.

- `Unary` and `Streaming` give attempts, verified successes, calls per second,
  and end-to-end `P50Us`, `P99Us` and `P999Us` (99.9th percentile). An unused
  method is null. Streaming latency includes enumeration and disposal. Each
  64 KiB worker histogram records every latency in stopwatch ticks. Percentiles
  use the lower edge of the nearest-rank bucket, rounding down by less than 0.8%.
- Throughput uses the client window including the final in-flight calls.
  `StreamItemsPerSecond` counts individual values. `Traffic` gives the
  corresponding server handler totals per session, excluding warmup.
- `Client` and `Server` report process CPU time, managed allocations and
  thread-pool work items completed over each side's window. The server window
  spans the start acknowledgement through server drain. These totals include
  runtime and measurement overhead. The thread count is an end snapshot.
  Measuring thread wakeups and socket write system calls requires separate
  operating-system tracing.

For comparisons, keep the runtime, processor affinity, machine load and cell
options fixed. Repeat individual cells in fresh client processes to avoid
effects from earlier cells in a matrix.
