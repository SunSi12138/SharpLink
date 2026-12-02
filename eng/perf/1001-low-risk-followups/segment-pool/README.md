# SharedMemory segment pool comparison

This probe measures only the existing private staging/spill segment `RentSegment` and
`ReturnSegment` methods from a specified `SharpLink.Runtime.dll`. Both include their
real `ArrayPool<byte>` rent/return. It does not copy either pool implementation, and
it does not claim RPC or whole-transport performance.

From the repository root, build once with the installed SDK, without building other projects concurrently:

```sh
dotnet build eng/perf/1001-low-risk-followups/segment-pool/SegmentPoolProbe.csproj -c Release
```

Use the same target framework for both assemblies. Run after compilation and other
test processes have finished. Set labels to the actual source states being measured.

```sh
python3 eng/perf/1001-low-risk-followups/segment-pool/run_paired.py \
  --probe eng/perf/1001-low-risk-followups/segment-pool/bin/Release/net10.0/SegmentPoolProbe.dll \
  --base /path/to/base/SharpLink.Runtime.dll \
  --head /path/to/candidate/SharpLink.Runtime.dll \
  --base-label ACTUAL_BASE_SOURCE \
  --head-label ACTUAL_CANDIDATE_SOURCE \
  --output /path/to/new-evidence/segment-paired
```

If a library output lacks dependency copies, add one or more `--dependency-dir`
arguments pointing at the built unit-test output or another directory containing
the matching dependencies. A single process loads only one variant.

Defaults: staging/spill; 1, 4, 8, 16 workers; 2,000,000 **total** measured operations
per process, spread evenly across workers; 100,000 warmup operations **per worker**;
256-byte buffers; one timed rent/return sample per 1,024 operations. Use
`--operations`, `--warmup`, `--buffer-bytes`, `--workers`, and `--pools` to freeze a
different profile before a run.

For every case the runner first takes three base A/A noise samples, then runs ABBA
and BAAB. It keeps each process's JSON, stderr, exit code, command, DLL SHA-256,
runtime/platform/GC metadata, all sampled latency ticks, exact process allocation
counters, CPU time and elapsed time. It refuses to overwrite an existing results
directory and never retries failed samples. `summary.json` reports raw samples,
medians, A/A range and per-order comparisons without declaring acceptance.

Workers, delegates, sample arrays, synchronization and ArrayPool paths are created
and warmed before measurement. Workers wait behind a final barrier until process
counters have been read, so thread teardown is outside the window. Barrier and
other harness work inside the window remains included: nothing is subtracted from
allocation or timing. Full synchronous segment release finishes before measurement
ends. Sampled operation latency includes lock/stack contention and ArrayPool work;
it excludes worker wakeup. Process CPU timing includes the small boundary-counter
overhead. OS scheduling and runtime background activity can contribute noise.

This profile is a steady-state, 256-byte segment comparison. It does not cover
payload copies, new buffer size buckets, process cold start, complete RPC semantics,
or a full transport throughput/tail-latency gate. A pool lock regression here is
actionable; a win here alone is not a complete release qualification.

Count-based warmup does not prove tiered JIT/PGO stability in each fresh process.
Preserve noisy A/A outcomes; a separately declared longer-warmup or compiler
profile is a new experiment, not a replacement for failed or noisy samples.

See [the implementation and evidence report](../../../../doc/shared-memory-segment-pool.md)
for the recorded comparison. Its original probe was built as a standalone scratch
project before these source files were copied here. Program.cs, the project file,
and run_paired.py are byte-identical copies. Repository build properties may change
assembly metadata and thus the rebuilt probe hash; each run records its actual DLL
hash. The README alone was adapted to portable repository paths.
