# C03 packet writer publication retry — rejected experiment (archived)

**Decision: withdraw the production change.** On exact frozen merged #1073 dev
`bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077`, the final experiment
[47303952059](https://github.com/SunSi12138/SharpLink/actions/runs/47303952059)
used 10,485,760 measured RPCs per arm. In the independent instrumented census:

| Profile/order | A new writers | B new writers | A/B positive-count misses | B recovered |
|---|---:|---:|---:|---:|
| pending AB | 3 | 4 | 0/0 | 0 |
| pending BA | 3 | 3 | 0/0 | 0 |
| sync AB | 2 | 5 | 0/0 | 0 |
| sync BA | 4 | 5 | 0/0 | 0 |

All 29 writer creations observed across 83,886,080 measured RPCs were
zero-count observations, with 40 B shell and 1,048 B activation extents.
No growth rent allocations; no evidence of the targeted positive-count
publication race. Both census decisions INCONCLUSIVE_TARGET_NOT_REPRODUCED.
Pending raw non-regression passed, sync STOP_PAIRED (AB long-window
increase 0.0031681 B/RPC, all-window increase 0.0024307 B/RPC). Raw strict
zero failed. No causal attribution of unrelated process bytes.

The original executable experiment and tests are preserved at pinned
commit `54187998c6588ceca5faba97684c398b952f4f84`. Check out that commit
to reproduce the historical paired/census scripts. They intentionally
reject this restored product tree; do not reinterpret them as active
qualification of the reverted branch. The original driver and driver tests
are retained here as archival diagnostic code, not invoked by current CI.
Earlier failed/inconclusive runs 47291712645 and 47294891508 are retained.

## Retained integration repair

The same final run passed all ordinary workflows, 2411/2411 unit tests
(with the three rejected retry tests), 773/773 integration tests and
12/12 focused repetitions on each base/candidate. Retain the explicit
two-endpoint client readiness barrier, exact original Prepare assertions,
failure counts and published retirement barrier. The old failure's precise
clause was not logged, but the missing precondition was real.

Restore the buffer pool, its three experiment-only tests, and the four
historical exact suite count scripts plus meta-test to the exact base blobs.
Run ordinary correctness checks and focused 12/12 + 12/12 checks on the
repaired test against identical shipping source; the old rejected
performance gates are no longer active on this test-only PR. No new
production allocation or performance claim.

## Follow-up

Investigate actual writer peak demand and returned/retained/outstanding
ownership, and the observed 216 B ReadStart scope, on the merged base
in a separate diagnostic-only branch. No preallocation, exclusion or
measurement-mode change until the cause is supported.

<details>
<summary>Original preregistration and repair history (archived)</summary>

# C03 packet-writer counted publication retry

Frozen base: merged #1073 dev bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077.
Previous exact census [47263597468](https://github.com/SunSi12138/SharpLink/actions/runs/47263597468)
observed actual 40 B packet-writer shell creation and 1,048 B activation
scopes during RPCs. #1073 removed most call-state misses; [47284997471](https://github.com/SunSi12138/SharpLink/actions/runs/47284997471)
still has occasional allocations, including a 32,024 B unassigned window.
The latter is not attributed to the writer pool. The cause of writer shell
creation is not yet proven: it may be genuine concurrent demand, not a race.

Candidate: only after a failed first dequeue, inspect the existing retained
count. A positive count can represent a return reservation before queue
publication, or a previously dequeued writer before the count decrement.
Bound added work to four nonblocking dequeue attempts separated by 16/32/64/128
spin iterations; stop when count becomes nonpositive. No new lock, prewarming,
capacity, buffer retention, disposal semantics or ownership change. The count
remains consumed once by RentCore on successful borrowing. A real empty pool
or still-unavailable writer falls back to original allocation. Bounded added
iterations do not prove a wall-clock latency bound (the existing queue
implementation can itself wait for an in-flight slot publisher). Test seam
is optional on the slow path only.

## Qualification

Both pending and sync c8 use the already validated #1073 deferred-injection
overlay and exact raw-zero predicate: 32768 RPC warmup per worker, four
repetitions of 65536 and 262144 calls per worker, 10,485,760 measured RPCs
per arm, all raw windows and controls retained. No production benchmark
changes, subtraction, preallocation or modified prior gates.

Two independent modes:
- Raw A/A, AB, BA: unchanged A/A spread limits .040 pending / .004 sync and
  3% QPS/CPU limits. Because the target is a rare ~1KB site, require raw
  non-regression in both long and all-window B/RPC: increase <= max(.001,
  absolute corresponding A/A mean difference). Require actual targeted
  site savings separately, not a whole-process saving smaller than noise.
  A raw pass alone never demonstrates allocation improvement.
- Site census: AB/BA with the same window schedule. Identical rare-event
  instrumentation records positive/empty count at initial miss, actual new
  shell and activation extents, and candidate recovery counts. No added
  counter or GC query on successful first dequeue. These observations are
  not an atomic inventory and scopes perturb timing; recovered events prove
  the retry returned an object after an initial miss but not that all earlier
  observed misses were avoidable. Record controls and warmup separately,
  compare measured RPC windows only, and preserve raw strict-zero decisions.
  For a site pass in both orders require a reproduced baseline positive-count
  miss, actual candidate recovery after positive observation, fewer positive
  misses, fewer total newly constructed writers and fewer total new-writer
  bytes. No target reproduction or net saving means inconclusive, not pass.
  Existing-writer activation/growth and other allocation sites are not
  claimed eliminated.

Hosted performance is directional, no dedicated-host or latency-tail
qualification. Three deterministic isolated queue tests cover publication
after initial miss, true empty and stale positive count. All historical
exact census counts are updated. No auto-merge. If the targeted causal
hypothesis is not supported, retain evidence and do not keep the production
change solely because another site reduced raw bytes.

## Census repair and event-first reporting

The initial census jobs in run 47291712645 failed compiling the baseline
overlay (CS0649: both recovery counters are never assigned in A). Explicitly
initialize them to zero; do not disable warnings. Print build errors in CI
and preserve the full original build log. No change to shipping source,
tests, workload, thresholds, comparison orders or target pass rule.

In addition to exact writer construction and recovery counts, report
new-shell/activation allocating-scope counts, all actual backing-array rent
calls at activation and growth, positive-allocation rent scopes, their
bytes and the exactly-1048-byte subset. Count only on rare actual rent
branches, not on every reused writer. Record absolute counts and event
rates per million measured RPCs, each window and warmup/control counts
separately. A positive current-thread allocation scope is an occurrence,
not an exact count of every managed object inside ArrayPool. New-writer
activation includes its nested buffer-rent extent, so these byte totals
must not be added together. Mean B/RPC remains a raw non-regression and
strict-zero witness, not the main evidence of a rare-site optimization.
The original exact site gate is unchanged: no reproduced positive misses
or no net construction/byte saving means inconclusive.

## Prepare integration readiness repair

Run 47294891508 failed the compound Prepare assertion in
RuntimeDynamicResolverRequiresExactPreparationAndPreservesEndpointAdmission.
The old test waited for slot Ready (which guarantees at least one Ready
connection) and server registry counts, but asserted two client selector
options. The server's active connection count can become visible before
the second client's readiness/selection snapshot is published. This is a
real missing precondition; the old compound assertion did not identify
which of its clauses actually failed, so this is not a proven attribution
of that historical failure.

Keep the original slot wait and server counts, explicitly await the
captured runtime child's WaitForReadinessAsync(2), and require the exact
two endpoints/two connections. Capture and report every original Prepare
assertion component; keep synchronous repeat Prepare, one selector call,
two options, no admissions and exact peer binding counts. Also await
published one-endpoint topology after resolver retirement, while retaining
the original server-side condition. No fixed sleep or relaxed assertions.
The fixture uses the existing private GetSlot via test-only reflection;
shipping source and public API remain unchanged.

Separate focused correctness job uses this identical fixture in disposable
worktrees of the exact merged base and candidate. Build once per arm and
run the single exact integration test twelve times per arm in a fixed
alternating order, with no retry-until-pass. Require exit zero, one passed
test and no failed/skipped tests each time; preserve all logs and receipts.
This checks repaired fixture behavior independently of writer changes,
not whether the historical compound failure can be reproduced. Keep the
full integration suite as a mandatory gate. Both focused and full tests
must pass before allocation/performance jobs start.

</details>
