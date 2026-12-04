# D03 / CI01 increment 1 — timed Client Unary interceptor waiter

Tracks #1071 D03/CI01 and #1001 C08/F06. **Experimental, do not merge before actual qualification and independent review.** Exact merged dev `06c83d9e34a377cb9bf6572cdf484b1c036fba44` (#1070). Independent of unmerged #1072 R01 and #1073. No production source from either draft is stacked here.

## Hypothesis and scope

ClientInterceptorState.AwaitInvocationWithinFrozenDeadlineAsync currently converts a genuinely pending invocation to its single Task receipt, then calls the general absolute SharpLinkTimer.WaitAsync with CancellationToken.None. This adds a linked CTS and Task.WaitAsync cancellation proxy just to detach the logical wait from the original task. For this specific Unary wait, directly race the existing source Task and AbsoluteDeadlineSignal task via Task.WhenAny. WhenAny unregisters its losing completion action. No independent waiter cancellation is required; cancellation of the source is still a terminal result, with original identity. Keep the frozen absolute clock, the existing timer creation/arm/recheck/disposal, result arbitration, original AsTask receipt, and abandoned-source observation unchanged. Deadline notification does not itself consume or cancel the source, and late result/fault must remain observed. Preserve sync-completed shortcut, untimed and all other RPC shapes. No new pooling, no public API/ABI/wire or original gate change.

This deliberately does **not** remove AsTask, the per-wait timer, TCS or remaining observer frames. Direct source-backed rendezvous is the next independent CI01 increment only after this narrower hypothesis is measured. Do not claim all D03/CI01 complete. Source-level allocation evidence, not a predicted B/RPC saving. Compare deadline-versus-source terminal timing and logical/physical lifetimes before adoption; earlier generic cancelable waiter remains unchanged.

## Correctness

Extend existing tests without changing test discovery count. 18 actual Client Unary short-circuit cases: Task-backed and single-consumption IValueTaskSource-backed; success/fault/caller-token cancellation before deadline, after actual timer expiry with source still pending, and at absolute expiry before timer callback runs. Check original success/exception/token identity, terminal deadline priority, one physical GetResult, no early physical completion or transport creation, and balanced logical invocations. Existing real next/transport interception and integration generation tests retained. Extend controlled provider tests for time advancing during CreateTimer/Change and normal timer disposal exactly once. Any source contract, timer, context, late fault or physical owner issue rejects the candidate.

## Frozen independent evidence

Same exact prepared generated TCP value-only Unary, no retry, no caller cancellation, no Activity/exporter, same fixture and SDK in A/B worktrees. Identical temporary M01 overlays only; counted direct client interceptor (return next(context)) hits once per actual RPC. Preserve original handler proof, same physical Session/binding drain, all exact raw byte windows and injected late allocation control. Meter on has real complete call/attempt receipts. Profiles:
- interceptor, Meter off and on: pending-timed (real suspended handler), sync-timed (still actual network response wait), sync-untimed guard.
- plain, Meter off: both timed handler shapes as ordinary Unary guard.
- independent marked pending-timed traces, Meter off/on, with raw complete stacks/types, source AsTask/absolute signal and removed wait proxy/linked CTS categories. Require observed baseline target; lost events or missing RPC stacks invalidate. Zero sampled ticks are only diagnostic and require stackful warmup evidence. No changes to original historic readers or strict raw-zero predicate.

Release .NET 10 JIT, c8, 32,768 warmup RPCs per worker, two fixed long windows of 1,048,576 RPCs per arm plus original smaller/control windows; distinct physical-core selection when available. Fresh processes A/A before AB then BA, no rerun to erase failure. Predeclared A/A spread <=8 B/RPC, each timed interceptor AB/BA saving >24 B/RPC; untimed interceptor increase <=8 B/RPC (same noise band); plain A/A spread <=0.25 B/RPC and increase <=0.05 B/RPC. All A/A timing within +/-3%, QPS >=97%, CPU/RPC <=103% on each direction. No relaxation of existing budgets or prior R01 gates. Preserve raw results and first failures. Hosted directional only; optional dedicated dispatch when provisioned. Final c1/latency/retained memory and independent review still required. No actual local build or benchmark in this editing environment; all measurements pending.

`python3 eng/perf/d03-unary-interceptor-deadline/run_paired.py --baseline 06c83d9e34a377cb9bf6572cdf484b1c036fba44 --review-host hosted --mode interceptor --meter off --output /tmp/d03-paired`

No automatic merge. Keep #1071 D03/CI01 open until the remaining bridge/ownership work and full evidence are resolved.


## R1 immutable result — 4f2b1b84, dev 06c83d9e

[Original workflow 47282102580](https://github.com/SunSi12138/SharpLink/actions/runs/47282102580). All 2405 Unit and 773 Integration tests passed; both allocation traces passed, with 655360 real RPCs/arm, complete markers and zero lost events or missing RPC stacks. Linked CTS and cancellable Task proxy no longer appeared in candidate samples. This is allocation-site evidence, not exact-byte attribution.

- [Meter Off](https://github.com/SunSi12138/SharpLink/actions/runs/47282102580/job/144872345089): pending AB 1776.016239 -> 1456.024441 B/RPC, QPS +3.42%, CPU -2.74%; BA 1776.017746 -> 1456.024326, QPS +1.38%, CPU -1.85%. Both passed. Sync A/A QPS +3.07% exceeds 3%; stopped before sync AB/BA.
- [Meter On](https://github.com/SunSi12138/SharpLink/actions/runs/47282102580/job/144872345090): pending AB 1968.027626 -> 1648.023281 B/RPC; BA 1968.022789 -> 1648.005711. Both passed allocation/CPU/QPS. Sync AB 1967.993259 -> 1647.995033 B/RPC, QPS -3.93%; STOP_AB, no BA or untimed comparison.
- [Plain guard](https://github.com/SunSi12138/SharpLink/actions/runs/47282102580/job/144872345066): pending directions passed; sync A/A QPS -3.34%; no sync AB/BA.
- [PR Fast](https://github.com/SunSi12138/SharpLink/actions/runs/47282141910): test nested foreach indentation failed formatting; allocation gate c1 range 410.272..460.634 B/op, median 432.022, spread 50.362 > 50. Preserve both failures; no evidence the spread is caused by interceptor changes. All other allocation budgets passed; 47 Push / 5 Observable instruments raw zero. Other official PR workflows passed.

R1 therefore remains unqualified for adoption. About 320 B/RPC savings in both pending profiles justify the next **distinct** candidate, not relabeling or rerunning R1 to select a pass.

## R2 — direct ValueTask rendezvous with an unpooled owner

Keep actual dev 06c83d9e and R1 as explicitly pinned independent comparisons. No new public API, no retry changes. For pending timed Client Unary only, select a one-shot UnaryInterceptorDeadlineRace when the actual provider is TimeProvider.System. Preserve R1 specialized Task wait for custom providers and original behavior for other RPC shapes, untimed and already-successful operations.

The direct owner registers exactly one original configured ValueTask awaiter, consumes its result/fault/cancellation even after logical expiry, and publishes neutral readiness through ManualResetValueTaskSourceCore. The logical consumer rechecks the frozen deadline before claiming source outcome. The owner retains its one timer and disarms/disposes it, serializes publication and logical disposal, detaches the stored readiness continuation after consumption, clears the source awaiter on its callback, and ignores queued timer callbacks after closure. No pooled owner reuse or timer recycling. This is intended to remove AsTask bridging (where the underlying source actually needs a bridge), separate AbsoluteDeadlineSignal/TCS/Task, Task.WhenAny and specialized timer async wait state machine on the System route. It introduces its own owner/gate/callback; exact net savings and scheduling costs require measurement. A direct Task-backed pass-through need not allocate AsTask in the baseline; don't attribute its savings to a missing bridge.

Fix original formatting by using explicitly braced nested loops. Keep original 18 custom-clock logical races, add real System clock cases (Task/source-backed, success/fault/cancel before deadline and late physical publication after real expiry), six deterministic direct-owner exact-boundary source outcomes, and controlled CreateTimer/Change/normal disposal tests. Discovery counts unchanged. These tests are not claimed passed until CI receipts. Actual retained heap and tail latency remain open; do not pool the owner until physical callback exit and bounded retention are demonstrated.

R2 workflow:
- Fresh dev -> R2 pair for original direct interceptor Meter Off/On and ordinary Unary guard; same predeclared thresholds and original receipt predicates.
- Independent R1 -> R2 pair for direct interceptor and a real next(context) pooled source-backed fixture, Meter Off. The source-backed fixture is identical in both arms; its added pooled async helper is a measurement overlay, not shipping code. Source-backed baseline trace must actually observe ValueTaskSourceAsTask before asserting bridge attribution.
- Separate trace arms for direct Meter Off/On and pooled source-backed Meter Off. Allocation samples never replace untraced exact windows.
- Preserve R1 raw artifacts, all failures, prior gates, exact raw-zero predicate and actual per-window handler/interceptor/physical-drain witnesses. No automatic merge; full final qualification remains open.

New R2 evidence pending. No local .NET build or performance measurement.


## R2 evidence interruption and test-only repair

The original R2 product commit `63e6e74125022f75d06636b83239cc494ef23d7b` is unchanged. [Original R2 workflow 47285156702](https://github.com/SunSi12138/SharpLink/actions/runs/47285156702) stopped before any paired or trace arm: 2404/2405 Unit tests passed, with only the existing StopAsyncShouldNotRunShutdownCallbacksBeforeReturning failing its immediate scheduling-dependent publication check. The independent [PR Fast run](https://github.com/SunSi12138/SharpLink/actions/runs/47285162839) passed all 2405 Unit tests, formatting, generator/load suites and the ordinary allocation gate; SHM c1 spread 9.684 B/op, negative allocation control rejected. This is a suspected test scheduling race, not a confirmed Deadline correctness defect. Preserve the failed run and skipped experiments.

[Original Observable qualification 47285162833](https://github.com/SunSi12138/SharpLink/actions/runs/47285162833) failed one fixed-tier concurrent window because its two recorded intervals did not overlap; recorded bytes were all zero. A start barrier outside the measurement cannot guarantee actual concurrent callbacks after a worker is descheduled. Repair the probe using a preallocated, one-shot callback rendezvous inside the first real poll of each warmup/measured parallel window. Both actual callbacks must reach the rendezvous before either can proceed, with a bounded timeout; self-unhook before the remaining polls. Keep the independent functional callback barrier, outer window-start barrier, independent thread IDs, strict timestamp overlap check, 8192 polls/window, all 12 raw windows, exact zero predicate, positive injection control, and both JIT modes/two fresh trials. Require eight rendezvous arrivals. Do not discard or subtract synchronization allocations. Parallel timing now includes one rendezvous per window, so do not compare its ns/poll directly with the prior uncoordinated probe.

Repair the StopAsync test by awaiting return publication within five seconds while the registered callback remains blocked, assert the stop operation remains pending, and only then release/join. Bound callback-start waiting too. The production StopCoreAsync awaits CancelAsync; a synchronous/blocking StopAsync still fails the return deadline. Existing test census is unchanged.

Only tests/evidence files changed in this repair; no src modifications, no thresholds weakened, no rerun-to-select policy. D03 M01 comparisons never run the Observable probe. To preserve identical measured source inputs, the scripts whitelist only that known qualification probe difference, restore the exact pinned baseline probe in the temporary candidate worktree, verify every tracked benchmark/build input byte and census, and record original/normalized SHA256 and the full overlay diff. Ordinary allocation and Observable qualification jobs still build the corrected checked-in probe. No original receipts overwritten. R2 performance remains unmeasured until the new workflow completes.
