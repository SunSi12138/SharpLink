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
