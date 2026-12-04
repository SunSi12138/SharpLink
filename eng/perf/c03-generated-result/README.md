# C03 stacked experiment: private generated Unary result owner

Parent: [PR #1064](https://github.com/SunSi12138/SharpLink/pull/1064) at 0a08a24cb3455cc6969374d59d583c5db899697d.
This draft does not alter the parent. The parent remains unmerged and its direct dev A/A
was inconclusive; this separate causal comparison cannot qualify the parent.
Historical final ready-context comparison: 133.825 B/RPC, 607/811 sampled allocations
at the generated result state-machine site. See run 47129624769. No exact byte attribution
from tick counts.

## Hypothesis and implementation

.NET's PoolingAsyncValueTaskMethodBuilder caches one frame per thread and per core.
High-frequency TCP Unary execution can rent on one thread and consume on another,
so a private shared bounded owner may reduce misses. Keep the existing generated helper
and collectible guard, synchronous successful result path, concrete codec/Task/stream
fallbacks and closed TResult/stub scope. Only genuinely pending noncollectible interface-codec
ValueTask<TResult> uses the new owner; already-completed inputs or suppressed flow use the
old pooled async helper. No public runtime or generated ABI change.

Owner: cached callback and captured ExecutionContext; unsafe registration with no scheduler;
serialize the original result exactly once with existing null validation and codec.
Publish success/fault/cancellation through ManualResetValueTaskSourceCore<bool>. Clear task,
codec, writer and captured context. Wait for both publication to exit and consumption to exit
before reset and return. Retain at most 64 owner objects per eligible closed stub/result type,
8 shards x 8 slots; home captured on rent, cross-thread return, opportunistic steal.
A miss allocates a fresh owner; excess is not retained. Cold static array, scan/atomic overhead,
generic code size, exception paths and retained footprint are costs to measure. Valid ValueTask
single-registration/consumption contract required; no claim to support broken sources.
Do not require identical continuation flags or exact scheduling, but preserve result/error,
context isolation, ownership and cancellation correctness.

Tests exercise actual emitted helper via the contract's real stub factory, pending and
registration race, producer ambient restoration, handler fault/cancel, codec fault,
nullability, suppressed flow and publication/consumption overlap with 96 concurrently
live owners (greater than retained capacity). Existing generator shape, integration,
unit and isolated owner tests remain. Existing collectible guard retained; targeted
unload/residency and Trim/AOT evidence still required before merge.

## Frozen experiment

Long-window A/A -> AB -> BA against exact parent using the parent's schema-v2 Meter-Off M01
with identical temporary timing/binding overlays; 2,097,152 RPCs per measured arm, 8 workers,
both pending and sync guards, unchanged 8 B/RPC A/A span, >24 B/RPC pending savings, CPU <=103%,
QPS >=97%, and <=8 B/RPC sync allocation increase. Stop on first failure; no resampling.
Separate marked EventPipe trace against the same parent, preserve all source stacks,
classify compiler-generated frame and new Owner separately. Diagnostic traces do not
qualify exact bytes or timing and can run if A/A is inconclusive after correctness passes.

Draft stacked experiment only. No merge, no strict zero claim, no automatic promotion.


## Validated experimental head and review status

Exact measured candidate fb2adc730c2f31570f17d369ccf053c3095c4e9a, parent 0a08a24cb3455cc6969374d59d583c5db899697d.
[Run 47135868005](https://github.com/SunSi12138/SharpLink/actions/runs/47135868005):
301 generator, 2393 unit, 3 isolated and 759 integration cases passed (3456 total);
the pre-existing integration accept-failed unobserved-task warning remains.
Pending A/A passed; AB and BA each measured 2,097,152 successful RPCs per arm.
Combined 135.184542 -> 64.117731 B/RPC (saving 71.066811, -52.57%),
90696.400 -> 92147.051 RPC/s (+1.60%),
35.347212 -> 34.801931 process CPU us/RPC (-1.54%).
AB saved 71.645191 B/RPC, QPS +0.39%, CPU -0.60%;
BA saved 70.488430, QPS +2.82%, CPU -2.46%.
Sync A/A and both paired guards passed: 0.008883 -> 0.010159 B/RPC,
QPS -1.18%, CPU +0.47% aggregate. Small observed sync decrease is not proof of exact parity.
[Raw paired](https://github.com/SunSi12138/SharpLink/actions/runs/47135868005/artifacts/15739699290).
[Raw traces](https://github.com/SunSi12138/SharpLink/actions/runs/47135868005/artifacts/15738698687).

Official PR API Inventory, packaged Trim/NativeAOT and Package Smoke passed. The first
[PR Fast run 47135884631](https://github.com/SunSi12138/SharpLink/actions/runs/47135884631)
failed the inherited pre-fix dispatch source parity guard and the SharedMemory c1 allocation
stability gate: median 428.856 B/op <=1450 budget, spread 50.906 >50.0 B/op.
Keep that raw failure ([artifact](https://github.com/SunSi12138/SharpLink/actions/runs/47135884631/artifacts/15739724179)).
This follow-up merges the parent's test-only parity fix 39089891f31986454a8338459fbb165420140890, updates review evidence
and does not change shipping sources or measured benchmark inputs. No immediate repetition of
the custom paired experiment for review-only changes. Official checks on the updated head
are separate; do not waive the SharedMemory stability failure or raise its budget.
Parent direct-dev A/A remains inconclusive. Review, independent stability qualification,
full owner retention/collectibility and latency evidence remain required before merge.

## Residual attribution from the original raw trace

Both arms 655,360 measured RPCs, 30 markers, zero event loss, every tick has a stack,
zero measured harness-only ticks. Exact observed types (A -> B counts):
- generated async StateMachineBox (sampled object size 136 B): 634 -> 0;
- ServerRequestPermit (64 B): 197 -> 204, all at
  ServerCallAdmission.TryReserveDispatchCall -> DispatchRpcCore. The existing single
  reusable plain permit slot has a heap fallback on contention; object count/miss rate
  is not measured by allocation ticks;
- QueueUserWorkItemCallbackDefaultContext<System.Object> (32 B): 5 -> 198.
  In A the five are from ObserveReadyInvocation / ManualResetValueTaskSourceCore.OnCompleted.
  In B, 197 are ThreadPool.UnsafeQueueUserWorkItem -> ManualResetValueTaskSourceCore<int>.SignalCompletion
  -> RpcAllocationBaselineService.HandlerSlot.Execute; one is the ready-response registration race.
  The producer uses RunContinuationsAsynchronously=true, and the new public awaiter delegate
  registration differs from the CLR box-aware scheduling path. This is real measured allocation,
  not subtractable harness overhead. Preserve the original fixture and measure scheduling
  alternatives separately; do not label it a universal 32 B/RPC cost.
- remaining B sample: one System.Object[] (144 B).
The sampled object sizes describe individual observed objects, not per-RPC bytes.
Exact allocation remains nonzero. The next independent experiment targets permit reuse
without changing the source or the async handler workload.


## Review follow-up on the current stack

Parent #1064 is now 22a0eff179b97360debfb91d61f09b09c5ff8553, containing current dev
2e0d28cc9fd99358ce6bac9807d6fd265c394012. Merged its complete tree without rewriting
the previously measured product or the old evidence. The original #1065 frozen result
0a08a24c -> fb2adc73 remains historical and independent. The parent's subsequent
[hosted direct study](https://github.com/SunSi12138/SharpLink/actions/runs/47151870496/artifacts/15749487906)
2e0d28c -> 5c53d7c passed pending/sync A/A, AB, BA (505.627 -> 135.408 B/RPC);
dedicated qualification remains absent. Do not compound percentages or use the
old child evidence as a direct current-stack result.

Address reviewer findings without a production-source change:
- Use a dedicated emitted closed long pool for publication identity test. Extract
  actual registered owner from the input's public continuation registration state,
  prove it is neither in Slots nor re-rented throughout the blocked publication,
  enforce the barrier again before release, propagate callback timeout separately,
  and rent all 64 slots afterwards to prove reuse of the original owner. The other
  live rentals stay at 63 so the held owner's eventual return cannot legitimately
  be dropped due to a full cache.
- Four real generated TCP shutdown scenarios: actual generated result-source
  registration, explicit detached ready and contextful fallback, connection
  close and real forced StopAsync. Hold handler result until terminal winner,
  check original writer/capacity/binding/map live, consume once and drain,
  inspect actual retained owner and writer state, and parse captured real outbound
  frames for absence of a late response. The writer checks prove no active
  lease/duplicate retained reference; no extra shipping return-call counter.
- Actual server-owned collectible generated stub from the existing dynamic
  plugin, assert the closed result pool is disabled, complete a genuinely
  pending server call, unregister both endpoints and verify weak-reference
  collection of stub/registration/types and ALC.
- Six real closed generated result pools (3 distinct stubs x int/long) in
  separate evidence-only benchmark processes; 576 simultaneous pending requests,
  saturation and drain, 384 expected retained owners at 64 per pool, measure
  warmed selected owner+delegate and array allocation sizes, exact retained
  slot census, weak-reference collection and approximate process heap delta.
  Baseline CLR private pool retention is not reflected. No full process
  retention bound inferred from six representative pools.
- Repeat the parent's fixed-order, physical-core-aware host evidence protocol
  for this exact current parent and candidate: current parent SHA check, identical
  benchmark/SDK inputs, warmup 32768, fixed measured windows and unchanged gates.
  Separate diagnostics use fixed A/A, AB, BA fresh-process latency order (sync
  and pending c1/c8), raw ticks and host/SDK/topology receipts. Hosted remains
  directional; optional dedicated runner only when provisioned.
- Trace reader and its driver now reject missing RPC stacks as inconclusive;
  preserve raw ticks/summary, no change to historic trace validity (both 0 missing).
- Previous official Extended failed MSB4018 during Debug due to deps.json sharing.
  Independent same-head Extended-confidence workflow copies all original steps
  including codec matrix, but serializes restore/build/pack and disables node
  reuse to isolate the build artifact contention. No global workflow change,
  test/gate removal or claim that a past official failure was a pass. This is
  an additional Extended-equivalent run, not a replacement for official CI.

All original failures and links remain above. No automatic merge or declaration
of complete qualification before actual new receipts/review.
