# D03 / R8 — final review record

**Candidate for review, not approved for merge.** Scope frozen at R8; no R9, public API/ABI/wire changes or new production optimization. The previous experimental README and every historical run remain evidence, not statements about the integrated candidate.

## Revision and scope

| Role | Immutable revision |
| --- | --- |
| Previous D03 head / historical reproductions | [b8a8df9](https://github.com/SunSi12138/SharpLink/commit/b8a8df99d0df7d549b6c9bae7baad3d1919cfc42) |
| Original Dev baseline for historical receipts | [bd38fe2](https://github.com/SunSi12138/SharpLink/commit/bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077) |
| New Dev baseline, includes #1076 and #1078 | [a5bd951](https://github.com/SunSi12138/SharpLink/commit/a5bd951c4dd72d4306ecc2f362c1db0bb12845c2) |
| Integrated R8 product and tests | [09744dd](https://github.com/SunSi12138/SharpLink/commit/09744dd8de6fa1cc6d385fcb994a755d8be5ed97) |
| Historical R7 scheduler | [3eaae50](https://github.com/SunSi12138/SharpLink/commit/3eaae508dc5f736134af3e09c7bd31621e29f249) |
| Historical R8 product | [213a4fc](https://github.com/SunSi12138/SharpLink/commit/213a4fce10d20f5b0af06127633b816e22d96bbb) |

The merge includes the 35 upstream changed paths. The two overlapping files (Invokers and Telemetry) preserve upstream retry behavior and apply the exact prior D03 interceptor blocks. The D03 delta against new Dev has the same seven production paths and the same per-file additions/deletions as the historical D03 delta. No new optimization in this integration. The historical R7-to-R8 production delta is exactly the scheduler file; its R7 blob is `b00799f79acd5b34967d2135805aecd8a359be58`, R8 blob is `732ebf66fda641610a69a52ba00106905e7a3570`. R8 blob is unchanged in the integrated product.

Review the **[new-Dev to integrated-R8 comparison](https://github.com/SunSi12138/SharpLink/compare/a5bd951c4dd72d4306ecc2f362c1db0bb12845c2...09744dd8de6fa1cc6d385fcb994a755d8be5ed97)** (production/test delta), not the 35 upstream files as a D03 optimization.

## Production review map

| Area | Invariants to review |
| --- | --- |
| SharpLinkTimer.cs | Absolute deadline is authoritative; timer arming rechecks deadline; callback/cancellation/disposal ordering. |
| UnaryInterceptorDeadlineRace.cs | Exactly one physical ValueTask consumer; logical timeout/cancellation and late-source consumption; lease and registration ownership; bounded owner retention. |
| UnaryInterceptorDeadlineScheduler.cs | Bounded home/donor scan and lazy initialization; no multiple shard locks; fallback at true saturation; registration expiry, unregister and timer drain. |
| SharpLinkClient.Interceptors.cs, .Interceptors.Unary.cs | Existing at-most-once next contract, timed System-clock noncollectible-only eligibility, no public lifetime or ordering change, one consuming continuation. |
| SharpLinkClient.Invokers.cs, .Telemetry.cs | Preserve logical count release, error/terminal observation, telemetry/retry behavior, untimed and nonintercepted paths; upstream direct-retry path intact. |

Check the actual full-test source including cancellation/deadline/fault/late-consumption/ALC unload and the two historical read-allocation test-fixture adjustments. No new relaxed allocation assertion is proposed here. The no-GC controlled fixture is distinct from ordinary GC-enabled performance and does not prove a runtime counter defect.

## Historical evidence (not the integrated candidate)

| Receipt | Outcome |
| --- | --- |
| [Fixed duration 47484491711](https://github.com/SunSi12138/SharpLink/actions/runs/47484491711) | Correctness passed. 19/24 paired cells passed; 4 inconclusive A/A, 1 stopped BA. All 512 formal windows 42.00–54.21 s. Historical cumulative c8 timed Dev to R8: approximately 1776 to 392 B/RPC Off, 1968 to 584 On, ~1384 B/RPC saved. 11/12 cumulative cells and 8/12 donor cells passed. |
| [Baseline attribution 47727671948](https://github.com/SunSi12138/SharpLink/actions/runs/47727671948) | Exact diagnostic scopes: R7 created 5,403,512 private timers at 120 B each, R8 zero; R8 donor success 6,170,135 in the measured raw windows. All measured drains empty; owner/delegate counts constant. Timer variation accounts for ~31–36% of instrumented spread, not all allocation. |
| [Residual/long warmup 47741948826](https://github.com/SunSi12138/SharpLink/actions/runs/47741948826) | On R8 TCP c128 pending: post-heap warmup extended from N/8 to N. Four-window extreme spread Off 8.9763 to 0.2806 B/RPC, On 8.6512 to 1.7523. Long-warmup raw windows Off 397.46–397.74, On 590.57–592.32 B/RPC. ThreadPool boundary count stable at 9 in long runs. Four valid sampled traces nominate server permits and generated Unary owner/box churn; no exact residual-byte attribution or causality claim. |
| [Historical exact-zero failure 47741948751](https://github.com/SunSi12138/SharpLink/actions/runs/47741948751/job/146374910894) | SuccessfulSuspensionsShouldNotAllocateAfterWarmup reproduced 98352 B despite no-GC region. Strict zero unchanged. |
| [Read phase attribution 47744194025](https://github.com/SunSi12138/SharpLink/actions/runs/47744194025) | 14 full Unit executions, 33,712 cases passed, no reproduced 98352 B. Exact phase ledger and trace receipts valid. NO_REPRODUCTION_NOT_ROOT_CAUSE. |
| [Latest historical D03 47744193862](https://github.com/SunSi12138/SharpLink/actions/runs/47744193862/job/146382122460) | Unit 2408/2408; Integration 772/773, QueuedClientStreamCallerCancellationShouldReleaseAdmissionAndStreamResources failed P2-T04 resource drain. Not established to be the same issue as #1076. Do not mark fixed from that merge alone. |
| [Upstream #1078 PR Fast](https://github.com/SunSi12138/SharpLink/actions/runs/47743089521) | Upstream Unit 2409 passed; independent integrated correctness still required. |

Historical allocation figures are process-wide client+server generated RPC measurement, not a promise of an absolute per-client allocation or a new Dev result. All original negative/inconclusive receipts stand. NativeAOT preflight succeeded in the previous qualification; the full wider .NET 10/11 transport/concurrency matrix did not establish all-cell adoption qualification. Historical pool census showed no private-timer fallback in its R8 lanes and bounded retained stock; it is not a new same-host retained-memory comparison.

## Final qualification contract

`D03 R8 Final Review` is the active review workflow. The seven older D03 experiment workflows are explicitly manual-only, pinned to historical `b8a8df9`, with historical revision in artifact names; their original scripts and thresholds are unchanged. They are retained for reproducibility, not silently evaluated on a different product.

1. Independently run full Unit and Integration on exact new Dev and integrated R8. Expected Linux census 2409 Unit and 773 Integration, no failures or skips. Run both suites even when one fails, preserve both logs and exact source/test tree receipts. These are the current pinned-suite expectations based on the prior counts plus upstream changes; CI must confirm. Regression census parser tests remain active.
2. Only after both correctness jobs succeed, run the same eight priority matrix jobs / 24 cells: cumulative Dev TCP c8 JIT and actual NativeAOT (Meter Off/On); incremental R7-to-R8 TCP/SHM c128 JIT (Off/On). Each has pending-timed, sync-timed and sync-untimed.
3. The incremental A arm uses the integrated commit with only the pinned R7 scheduler blob restored in a disposable worktree. The B arm is exact integrated R8. Both arms share current upstream fixes and normalized benchmark inputs. Raw revision labels identify their parent commits; sourceVariant, exact scheduler blob, source diff and binary hashes identify the synthetic control separately. No production source is changed by qualification.
4. Fresh pilots of 1,048,576 calls choose an aligned fixed N for a 45-second target (cap 67,108,864). Both formal arms use same N. Initial warmup and separate latency warmup are aligned N/8 (minimum 262,144); **after the initial forced heap snapshot and before formal raw windows, use N RPCs**, as in the successful diagnostic. Validate and retain the post-heap warmup witness. No new instrumentation or changed GC configuration in formal raw windows. Keep both raw and both separate latency windows, actual handler/interceptor/Meter and physical drain checks, positive injection, exact process bytes, independent integer histogram census and four heap receipts. Each formal raw/latency window must be at least 30 s. No adaptive retries, no window dropping, no offset or sampled-byte subtraction.
5. Preserve original order PILOT-A/B, AA1/2, AB-A/B, BA-B/A. A/A spread <=8 B/RPC, QPS/CPU within 3%, P99/P99.9 within 10%; target cumulative timed saving >24 B/RPC, other cells increase <=8 B/RPC, throughput >=97%, CPU <=103% and conservative tail upper ratio <=1.10. A/A failure stops that cell before AB, AB failure before BA; continue remaining cells.
6. Hosted runs provide directional evidence only. Dedicated dispatch requires an existing provisioned `sharplink-perf` Linux x64 runner with at least four physical cores. No assumption that one exists. The workflow preserves host stats and heap receipts but does not approve retained footprint or quiet-host qualification automatically.

## Review exit checklist

- [x] Freeze R8 production scope and original history; integrate pinned Dev with no extra optimization.
- [x] Separate historical reproduction workflows from active integrated qualification; preserve source, thresholds and failing receipts.
- [ ] Exact integrated Dev/candidate full correctness, including current stream resource release and real timed collectible unload; official PR checks.
- [ ] All 24 final long-warmup paired cells, review raw reports, no relaxed gate.
- [ ] Review four post-GC retained-heap receipts and prior type census; identify any abnormal retained object/ALC growth. Quiet-host validation and wider cross-runtime coverage remain review decisions, not checked by the priority matrix.
- [ ] Resolve or explicitly evaluate the still-open historical 98352 B failure with reviewer; no silent waiver or claimed root cause from non-reproduction.
- [ ] Independent source review, including the two overlapping client files and historical fixture changes. Confirm adoption conditions; no automatic merge.

No local .NET compilation was available. Integrated correctness, native builds, final paired results and reviewer approval are **not yet established** at authoring.
