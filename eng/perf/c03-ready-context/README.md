# C03: fused Unary response owner, review evidence

Relates to #1001. Production source and targeted unit tests are copied exactly from the
validated experimental head 98792b90e03ce6ab3a90fe28f89944439b32336f. This review branch starts from dev 5c93d56d990312d5b2e5853164ca4b97596a8cc0;
dev's intervening changes were benchmark, workflow and documentation only. No experimental
history, rejected independent observer implementation, or old runner is copied into dev.
The review branch includes the standalone Activity-Off console test and keeps all old assertions.

## Evidence (historical exact heads, not yet a current-dev approval)

- [First independent observer rejected](https://github.com/SunSi12138/SharpLink/actions/runs/47085063066):
  CPU +5.38%, no merge.
- [Outer fused owner](https://github.com/SunSi12138/SharpLink/actions/runs/47097266993):
  pending 490.167 -> 304.458 B/RPC, throughput +1.09%, CPU -0.47%; sync A/A inconclusive.
- [Outer trace and integration](https://github.com/SunSi12138/SharpLink/actions/runs/47103122246):
  outer state-machine ticks 1126 -> 0, sync A/A inconclusive again.
- [Final isolated qualification](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769):
  fused vs final pending 311.720 -> 133.825 B/RPC, throughput +2.18%, CPU -2.60%;
  sync guard passed against fused; all 2396 unit/isolated and 752 integration tests passed.
  Inner response sampled allocation ticks 1054 -> 0, outer 0 -> 0; generated result 663 -> 607.
  [raw paired](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15737695573)
  [raw traces](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15732918867)
  [isolated receipts](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15734367325).
  The earlier readiness tests failed only on Activity-Off precondition and were moved to
  real standalone processes with the same assertions; no claim that old failed runs passed.
  Existing integration warning "accept failed" also occurred in the fused baseline.
- Separate experiments are not additive exact per-component bytes. Allocation ticks are sampled.
  End-to-end strict zero has NOT passed. Generated result continuation and other server
  allocations remain. No blanket claim about other shapes, platforms, AOT, telemetry or backpressure.

## Current review

Review the two-party return-to-pool join, original exact binding/scope ownership, single
consumption, producer context restoration, deadlines, errors and actual send backpressure.
The new workflow checks source identity with the previously tested head, runs full unit/integration
and three isolated cases, then directly compares the current dev ancestor with this head.
It uses schema-v2 M01, retains #1061 Meter witness, overlays timing and binding drain in separate
temporary worktrees only, with the same fixed long-window A/A, AB, BA gates (8 B/RPC noise,
>24 B/RPC pending savings, QPS >=97%, CPU <=103%). No retry-until-pass.
Hosted timing and enumerated drain are directional; strict physical tail, stable dedicated host,
latency/retention, Trim/AOT and official CI remain review/merge requirements.
No auto-merge. The generated result experiment is a separate stacked branch, not part of this PR.

## Direct current-dev attempt and review-CI hygiene

[Run 47134109175](https://github.com/SunSi12138/SharpLink/actions/runs/47134109175)
passed full unit, isolated and integration jobs. The paired job stopped before candidate
measurement: current-dev A/A long-window allocation range 503.847824–521.516174 B/RPC
(span 17.668350 > 8). Keep that result INCONCLUSIVE; no immediate retry of this protocol.
[Raw receipts](https://github.com/SunSi12138/SharpLink/actions/runs/47134109175/artifacts/15737517891).
Official API Inventory, CodeQL, packaged Trim/NativeAOT and PR Package Smoke passed.
PR Fast reported a test-only formatting error and three historical regression jobs reported
complete-suite census mismatches (2393 vs 2380; injected 2401 vs 2388). Update the exact
expected current counts (13 new in-process cases) without changing old/focused control
counts or the strict all-pass predicate, and fix the formatting. Three separate isolated
cases still run in the evidence workflow. No production/benchmark changes in the follow-up.
The failed A/A remains a merge blocker; require an independently justified stable-host
current-dev comparison. The workflow no longer automatically reruns for count/format-only
changes; manual dispatch is available for an explicitly approved new qualification.

The subsequent PR Fast attempt [47135507408](https://github.com/SunSi12138/SharpLink/actions/runs/47135507408)
passed formatting but reached the old admitted-dispatch source parity guard, which extracted
only the new compatibility wrapper instead of DispatchRpcCore. Update the guard to examine
the real core, explicitly normalize only the exact read-loop handoff gate/call/argument,
assert the awaited wrappers pass default/disabled handoff, and retain full remaining skeleton
comparison. No production change or timing rerun. The stacked experiment remains pinned to
0a08a24c, the identical production and benchmark ancestor; do not rewrite its in-flight evidence.


## Reviewer follow-up (head includes current dev 2e0d28c)

Address the three review threads without claiming completion prematurely.

P1: exact dev 2e0d28cc9fd99358ce6bac9807d6fd265c394012 merged, all benchmark and SDK files
kept equal. Explicit full SHA required by CLI/manual workflow; review checks it equals fetched
origin/dev. Prior A/A receipts remain failed. New fixed protocol selects four distinct physical
cores where exposed, records topology and /proc/stat, and uses 32768 warm-up RPCs per worker
(instead of 4096) because prior A/A repeatedly drifted between the first and second large window
despite more measured operations. This is a predeclared warm-up/host change, not selective
resampling. Keep the existing measured sizes, repeats, A/A and AB/BA thresholds. One attempt on
hosted is directional only; for formal qualification provision a quiet dedicated Linux x64
runner labelled sharplink-perf, with four distinct physical cores, exclusive access, fixed SDK/runtime,
and no parallel workload. On such a host, clean checkout of the review head:
```sh
git fetch origin dev:refs/remotes/origin/dev
python3 eng/perf/c03-ready-context/run.py --baseline 2e0d28cc9fd99358ce6bac9807d6fd265c394012 --review-host dedicated --output /tmp/c03-direct
```
No dedicated runner is assumed available; a hosted PASS is not a merge approval. Manual workflow
uses explicit baseline and optional dedicated input. Never retry an inconclusive protocol until
an independent change is justified.

P2 lifecycle: eight new cases exercise exact detached ready/fallback path with connection close
or real force StopAsync and either invocation pending or claimed send blocked by actual queue
pressure. Hold original external generation; assert single consumption, no late response, original
binding/scope/map/permit counts, no premature rent and cleared request-specific fields. Preserve
earlier tests and exact current full-suite count (2401; injected lease-race count 2409).

P2 resident/latency: separate diagnostic worktrees copy identical C03ReviewProbe source and
instrumentation, not shipping code. Direct warmed construction allocation including two Lock
objects, separately measure Lock size and derive shallow owner size. Rent 8192 simultaneously,
verify retained count exactly 4096 and cleared idle state; preserve approximate live GC heap
before, peak and after. This is a controlled pool saturation experiment, not production heap dump.
Separate two fixed windows each sync/pending c1/c8 and forced pressure c8, record raw per-call
Stopwatch ticks, P50/P95/P99/P99.9, process CPU, QPS, sampled active calls and exact M01 handler
counts/drain. Pressure uses real TCP with a 1-byte server send queue and 1ms delayed server flush;
requires observed actual pending send producers. Monitoring and latency instrumentation are
diagnostic, not substituted for the allocation/throughput gate. Compare results before deciding
whether to split owner fields. Do not claim review completion until data and reviewer agree.

The first review diagnostic job [144416720187](https://github.com/SunSi12138/SharpLink/actions/runs/47151870496/job/144416720187) failed compiling the temporary fixture because RpcSession was not namespace-qualified. Retain [raw failure](https://github.com/SunSi12138/SharpLink/actions/runs/47151870496/artifacts/15750870162). Correct only the overlay and isolate diagnostics into a separate workflow, so diagnostic repairs do not repeat the in-progress paired protocol. Unit and isolated cases passed in that original run. No shipping-source changes.

Second diagnostic attempt [47152787445](https://github.com/SunSi12138/SharpLink/actions/runs/47152787445) compiled the namespace fix but failed warnings-as-errors CS9216 on the warmup conversion of System.Threading.Lock to object via GC.KeepAlive. Warm the Lock using the already allocated typed array instead; no change to measured loops, product or paired protocol. [Failure artifact](https://github.com/SunSi12138/SharpLink/actions/runs/47152787445/artifacts/15751165298) retained.


## Current-dev hosted evidence and second review follow-up

[Paired job 144416720234](https://github.com/SunSi12138/SharpLink/actions/runs/47151870496/job/144416720234),
exact candidate 5c53d7cbd8faaf09e5523230b04eba66b2769a61 vs current dev
2e0d28cc9fd99358ce6bac9807d6fd265c394012. All pending/sync A/A, AB, BA passed, unchanged
gates, each measured arm 2,097,152 successful RPCs. Pending 505.626667 -> 135.408161 B/RPC
(-73.22%, saving 370.218506), QPS 52525.004 -> 53391.310 (+1.65%), CPU 59.184037 ->
57.989103 us/RPC (-2.02%). AB saved 371.314243, QPS +1.00%, CPU -1.28%; BA saved
369.122768, QPS +2.31%, CPU -2.76%. Sync 0.010075 -> 0.007793 B/RPC, QPS +0.87%,
CPU +0.18%. Strict zero failed, no waiver.
[Raw paired](https://github.com/SunSi12138/SharpLink/actions/runs/47151870496/artifacts/15749487906).
All 2401 unit, 3 isolated and 752 integration cases passed; preexisting accept-failed warning
remains. The second review acknowledges the lifecycle coverage can be closed.
No dedicated runner has been demonstrated. Hosted same-host evidence is valuable but is
not equivalent to exclusive-host qualification; do not rerun the completed paired study
merely to obtain a more favorable result.

[Original successful resident/latency diagnostics](https://github.com/SunSi12138/SharpLink/actions/runs/47153368707),
head 5fc147488854f205be8ab5129eaec5069b8a94ae, same production source.
Derived shallow object size 312 -> 488 B (+176), total fresh owner plus 2 Locks
392 -> 568 B. 8192 peak live rentals; exactly 4096 retained and all cleared in both arms.
The nominal full-cache delta is 720896 B (704 KiB); approximate measured process GC heap
retained increment 1634080 -> 2354800 B (difference 720720 B).
Every profile returned valid handler/drain/pressure receipts. This initial latency study
was only A->B and used first four logical CPUs, so retain it as directional, not qualification.
[Raw diagnostics](https://github.com/SunSi12138/SharpLink/actions/runs/47153368707/artifacts/15750057114).

Address the new P2 review by a separate host/sequence evidence protocol: same physical
core selection rule as the direct paired runner, actual effective affinity and full allowed
topology, SDK/lscpu hashes, host class, runner environment, cgroup CPU quota/throttling,
load and /proc/stat snapshots before/after every fresh process. Predeclare AB/BA for layout
and AA1,AA2,AB-A,AB-B,BA-B,BA-A for each sync/pending c1/c8 and pressure c8 latency profile.
Two fixed raw windows per process, unchanged C03ReviewProbe, validate all raw ticks against
reported quantiles and aggregate from raw ticks rather than averaging quantiles. Keep every
raw file, SHA, overlay, binary hash and comparison. AA is calibration evidence; no arbitrary
latency threshold or claim of formal latency approval. Hosted result remains directional,
even if all diagnostics complete. Dedicated dispatch optional only if a real quiet runner exists.
No product/benchmark change and no repeat of the previously passed throughput experiment.

Inherited Observable Meter gate: [47151885437](https://github.com/SunSi12138/SharpLink/actions/runs/47151885437)
failed because one of twelve paired windows did not overlap, despite all recorded bytes zero.
Preserve that receipt. Latest official head 5fc14748 [47153388885](https://github.com/SunSi12138/SharpLink/actions/runs/47153388885)
passed all four ZERO receipts and all positive controls with actual overlap verification.
That was the ordinary official CI on a diagnostic-code change, not a selected retry. It
does not demonstrate the earlier scheduling sensitivity is fixed. Keep the #1063 measurement
protocol improvement independent; no change to its tests or zero/overlap predicates here.
All official workflows at 5fc14748 completed successfully. Review/merge gates still open.
