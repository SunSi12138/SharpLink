# SharedMemory segment retention without return nodes

This implements the staging/spill segment-container portion of
[#1001 P01/T02](https://github.com/SunSi12138/SharpLink/issues/1001). The two private
SharedMemory pools previously retained segment objects in `ConcurrentStack<T>`;
each successful return created a new stack node. The change replaces only those
retention containers. PooledReadBuffer/PooledSpillBuffer owner allocation, byte
buffer size-bucket growth and broader transport qualification remain separate work.

## Implementation and ownership

[SharedMemorySegmentPool<T>](../src/SharpLink.Runtime/Transport/SharedMemorySegmentPool.cs)
owns a fixed array of reference slots.
[SharedMemoryPipeReader](../src/SharpLink.Runtime/Transport/SharedMemoryPipeReader.cs)
keeps a 256-slot pool for staging segments.
[SharedMemoryPipeWriter](../src/SharpLink.Runtime/Transport/SharedMemoryPipeWriter.cs)
keeps a separate 256-slot pool for spill segments.

The current managed thread ID selects a first slot. `Interlocked.Exchange` takes
and clears that slot on rent; `Interlocked.CompareExchange` publishes a returned
object only into an empty slot. If the first slot is unavailable, one bounded
scan visits the remaining slots. Fallback scans first read each slot with
`Volatile.Read`, so obviously empty/full slots do not cause unnecessary atomic
writes. There is no linked free list, separate retained count, lock, wait, or
thread-local retained object.

The caller still runs `Release` before publishing a returned segment and
`Initialize` after obtaining a rented segment. Byte arrays, sequence memory,
running indexes, written offsets and live next links remain the owner's
responsibility. The capacity limit therefore concerns **256 idle segment object
references per pool**, not total active segments, byte arrays retained by
`ArrayPool<byte>`, or total connection memory.

The null expected value used by return CAS and the unconditional rent exchange do
not depend on a stale free-list next pointer. Each successful exchange transfers
the actual slot reference once. As before, callers must return each owned segment
once; the owner Dispose tests cover repeated disposal after reuse.

The retained order becomes home-first rather than global LIFO. A scan may miss an
object that appears after its slot was inspected; a return may fail to claim a
slot during its pass even though concurrent activity subsequently leaves room.
Those are opportunities to reuse storage, not a globally linearizable
empty/full observation. A miss still allocates a segment; an unsuccessful return
drops the already-cleaned reference. No admission limit or guaranteed-hit promise
is introduced. Cold empty/full scans can inspect up to 256 slots, and cross-thread
migration or colliding home slots can increase scan work.

No public API, generated ABI, wire representation, payload ownership, cancellation
or flush behavior changes. The large pipeline file becomes shorter; the extracted
container has the single responsibility of bounded reference retention.

## Correctness and allocation tests

[SharedMemorySegmentPoolTests](../test/SharpLink.UnitTests/Runtime/SharedMemorySegmentPoolTests.cs)
contains nine tests. The eight staging/spill cases cover warmed complete
rent/return allocation, 256+17 simultaneous owners and overflow, cleared retained
references, repeated owner Dispose after reuse, and eight concurrent workers
without duplicate live ownership. The ninth test transfers the only idle object
between threads with different home slots and checks that it cannot be rented
twice. Process-wide pool tests are isolated from other tests with `NotInParallel`;
the concurrent scenario explicitly starts its own workers.

Final local targeted run: **9 passed, 0 failed, 0 skipped**, 233 ms, .NET 10.0.15.
The warmed allocation tests each execute 100,000 warmups and then 10,000 complete
rent/return pairs with `GC.GetAllocatedBytesForCurrentThread`; both measured
**exactly 0 total bytes**. Reflection delegates are compiled outside the window.

The two allocation assertions were also run against unchanged baseline production
code. Both failed as intended with **320,000 B / 10,000 pairs = 32 B/pair**. These
negative controls establish that the assertions detect the removed allocation.

The final local full-solution Release build, including shipping `net10.0` and
`net11.0` targets, completed in 12.90 seconds with **0 warnings and 0 errors**. This
build receipt is separate from the targeted test count. Wider final unit,
generator and integration results belong to the batch validation summary and are
not inferred from these nine tests.

Local receipts in the accompanying work evidence:

- `evidence/tests-final-shm.log` and its TUnit report under `evidence/tests/final-shm/`.
- `evidence/tests-base-shm-negative-console.log` and `evidence/tests/base-shm-negative-console/`.
- `evidence/build-final-v2-verified.log`.

These are local receipts, not GitHub Actions runs or a final committed-head CI claim.

## Profile, provenance and frozen decision rule

The comparison ran on 2026-12-01 using SDK **11.0.100**, runtime **10.0.15**,
Debian GNU/Linux 13 x64, AMD EPYC 9V45, workstation GC and Interactive latency mode.
`DOTNET_PROCESSOR_COUNT=4`; tiered compilation/PGO environment overrides were unset.
The 8/16-worker cases exceed that reported processor count.

Baseline source is
[`9a3b7bc13661857e093b9f523ee5548eaf11c100`](https://github.com/SunSi12138/SharpLink/commit/9a3b7bc13661857e093b9f523ee5548eaf11c100).
The candidate was built from the working tree at
[`4efcf175c0f19bf8b8c05316c1b5bee28a30d462`](https://github.com/SunSi12138/SharpLink/commit/4efcf175c0f19bf8b8c05316c1b5bee28a30d462)
with the atomic-slot change, labelled `4efcf175-plus-atomic-segment-pool` in the
raw records. `git diff 9a3b7bc1 4efcf175 -- src/SharpLink.Runtime` is empty: the
intervening merge changes generator work, not baseline Runtime source. The
candidate's informational version carries the checkout base; it does not identify
the uncommitted change by itself. Exact measured Runtime binaries are identified
by SHA-256:

```text
baseline:  7f742cebb21b58fdf92164b160f57d02927c7e23f6e25aaddc1a555a9cc0b22e
candidate: 1defec6efe7e039b27a34e82b05092bfd709f2cbdc23127e8ea48c6cb6fd1fdf
```

The [standalone probe](https://github.com/SunSi12138/SharpLink/blob/f40629597dc739406870dfa1e3dc161645d5217b/eng/perf/1001-low-risk-followups/segment-pool/README.md)
calls the actual private RentSegment/ReturnSegment methods, including
`ArrayPool<byte>` rent/return. Each sample starts and warms its workers before
measuring **2,000,000 total pairs**, with **100,000 warmups per worker**, **256-byte
buffers**, and one complete-pair latency sample per **1,024 operations**. Process
allocation counters include all workers and required synchronous release. Worker
teardown follows the measurement. Harness work inside the window remains included
without subtraction.

For each of two pools and four worker counts, three base A/A samples precede ABBA
and BAAB. The run retained **88 process samples, all exit code 0**, their raw
allocation counters, all sampled latency ticks, commands and metadata. The
frozen policy in `evidence/premeasurement-policy.json` requires investigation or
rejection of median elapsed/CPU regression over 10% and beyond the A/A range;
A/A throughput range over 20% makes timing **INCONCLUSIVE**. This policy was not
relaxed after observing either candidate.

The original probe was built from the standalone scratch `segment-probe` project.
Its `Program.cs`, project and runner are copied byte-for-byte into the repository;
only the repository README uses portable paths. Exact probe provenance:

```text
measured probe DLL: b137f236fcd3ae56096d419ba0060bf390ba10b9bde76593b5311d79ac8f9289
Program.cs:         a684f0b675cd2e60cade40a2a10018fa60a65e3e8cce90fff8978bc768ccbfee
project file:       bf543544b8fadfc2544506a46f2caefaeb52055b2c9311c2c09ce8a12d6d604d
run_paired.py:      c7e1a76bf463ad9e3c1366ae37099630e7385630e312ce60a7695a1db9eb1f09
```

Repository build properties may change version metadata and the hash of a newly
built probe. Each run records the actual probe and Runtime DLL hashes; the copied
sources are the reproduction inputs, not a claim that future builds have the
original scratch binary hash.

## Rejected first candidate

The initial fixed-array design used a short lock for each pool. It removed node
allocation but failed the frozen local performance rule. Spill with one worker
had a 5.0% A/A range, **+100.1% median elapsed** and **+99.3% CPU/pair**; spill with
eight workers had a 6.4% A/A range, **+90.6% elapsed** and **+23.7% CPU/pair**.
Those results rejected the design despite some sampled-tail improvements.

All 88 first-run samples remain in `evidence/segment-paired/`; the discarded
implementation and tests remain in `evidence/shm-single-lock-rejected.patch`.
The final implementation and evidence below use atomic slots, not that lock design.

## Atomic-slot results

Figures below are medians of the four A and four B samples in ABBA/BAAB. Values are
rounded for display; the raw files retain complete numbers. Mpair/s means million
complete segment rent/return pairs per second, **not RPC requests per second**.

| Pool / workers | A/A range | Base Mpair/s | Candidate Mpair/s | Median elapsed change | CPU/pair change | Local timing decision |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Staging / 1 | 2.36% | 23.789 | 37.886 | -37.98% | -38.17% | No regression signal within frozen local gate |
| Staging / 4 | 12.08% | 10.963 | 33.387 | -66.64% | -68.92% | No regression signal within frozen local gate |
| Staging / 8 | 29.59% | 8.226 | 21.507 | -62.12% | -65.85% | INCONCLUSIVE: A/A >20% |
| Staging / 16 | 33.88% | 6.710 | 55.183 | -87.84% | -88.51% | INCONCLUSIVE: A/A >20% |
| Spill / 1 | 9.86% | 24.739 | 35.205 | -29.63% | -29.89% | No regression signal within frozen local gate |
| Spill / 4 | 15.27% | 11.182 | 30.674 | -63.55% | -65.59% | No regression signal within frozen local gate |
| Spill / 8 | 31.80% | 8.360 | 52.747 | -84.00% | -86.63% | INCONCLUSIVE: A/A >20% |
| Spill / 16 | 29.37% | 5.359 | 40.630 | -86.56% | -87.49% | INCONCLUSIVE: A/A >20% |

### Exact allocation totals and sampled tails

Each bracket lists the four paired samples in their recorded order. Every sample
contains 2,000,000 operations. The P99 columns are the median of each process's
sampled P99, not a merged end-to-end RPC latency distribution.

| Pool / workers | Baseline total bytes, four samples | Candidate total bytes, four samples | Sampled P99, base -> candidate (ns) |
| --- | --- | --- | ---: |
| Staging / 1 | [64000432, 64000432, 64000432, 64000432] | [0, 0, 0, 0] | 65.5 -> 51 |
| Staging / 4 | [64000000, 64000000, 64000000, 64000000] | [0, 0, 0, 0] | 4277 -> 235.5 |
| Staging / 8 | [64000000, 64000000, 64000000, 64000000] | [0, 0, 0, 0] | 11231.5 -> 1057 |
| Staging / 16 | [64000192, 64000064, 64000064, 64000192] | [0, 64, 0, 128] | 46765.5 -> 456 |
| Spill / 1 | [64000432, 64000432, 64000432, 64000432] | [0, 0, 0, 0] | 61 -> 51 |
| Spill / 4 | [64000000, 64000000, 64000000, 64000000] | [0, 0, 0, 0] | 5058 -> 250.5 |
| Spill / 8 | [64000000, 64000000, 64000000, 64000000] | [0, 0, 0, 0] | 12644 -> 210 |
| Spill / 16 | [64000000, 64000000, 64000000, 64000040] | [160, 80, 0, 0] | 64202.5 -> 871.5 |

The nonzero 16-worker totals are retained as measured and have not been traced to
a specific source. They are not rounded to zero or dismissed as harness noise.
Consequently, these results do not establish strict zero allocation for the
16-worker profile or a guaranteed-hit property under arbitrary scheduling.

Final raw evidence is `evidence/segment-paired-v2/` in the accompanying work bundle:
`manifest.json`, `summary.json`, every `*.stdout.json`, every `*.stderr.txt`, and
`dotnet-info.txt`. Integrity receipts:

```text
manifest.json: 4f3e1a3b472261fd4b58dacc341338988baa142c7f69f20610858e2363355bb2
summary.json:  09e86e5207fc366199b0bb6749ef4712cce00a60dabdd3eb55860bb0550a4f9c
frozen policy: 9a279cf3a9eeb8e4c78f5655d65ef647cb9e320104966873140707573570c71c
```

## Qualification boundary

The synchronous component measurements support removal of the stack-node
allocation in the tested warmed paths. They do not include payload copies,
transport I/O, cold owner construction, new size buckets, connection setup or
whole-RPC processing. Count-based warmup in fresh processes does not prove that
tiered JIT/PGO was fully stable; the noisy A/A cases therefore remain inconclusive
under the original rule. Sampled quantiles are local supporting evidence, not
production QPS or a service-level tail-latency qualification.

The allocation budgets are unchanged. This is a bounded implementation improvement
with component evidence, not completion of P01/T02 or the full #1001 0GC contract.
