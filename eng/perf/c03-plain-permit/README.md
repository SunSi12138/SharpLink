# Stacked C03 experiment: bounded concurrent plain Unary permit slots

Parent: [PR #1065](https://github.com/SunSi12138/SharpLink/pull/1065) at ad13131fa8eb2530d6e64492635f4a9e81913f8a.
Both earlier PRs remain unmerged; do not treat this experiment as acceptance of their
unresolved direct-dev or SharedMemory stability gates.

## Original raw trace attribution (do not subtract from allocation totals)

Read the original [trace archive](https://github.com/SunSi12138/SharpLink/actions/runs/47135868005/artifacts/15738698687)
from run 47135868005, exact measured B fb2adc730c2f31570f17d369ccf053c3095c4e9a.
Both arms 655,360 measured RPCs, 30 boundary markers, no event loss, no missing stack,
zero measured harness-only ticks. B: 403 RPC ticks:
- 204 ServerRequestPermit, sampled individual size 64 B, all from
  ServerCallAdmission.TryReserveDispatchCall -> SharpLinkServer.DispatchRpcCore.
- 197 QueueUserWorkItemCallbackDefaultContext<System.Object>, individual size 32 B,
  all from ThreadPool.UnsafeQueueUserWorkItem -> ManualResetValueTaskSourceCore<int>.SignalCompletion
  -> RpcAllocationBaselineService.HandlerSlot.Execute.
- one additional 32 B queued callback from ManualResetValueTaskSourceCore<bool>.OnCompleted
  -> ObserveReadyInvocation; one 144 B System.Object[].
A: 197 permit ticks, 5 queued callbacks from ObserveReadyInvocation, 634 generated async boxes,
one Object[], one call-state object. These are sampled counts and sizes, NOT object frequency,
exact per-component bytes or subtraction credits. The whole-process untraced B allocation was
64.117731 B/RPC. The handler queues continuations asynchronously; public delegate registration
can allocate a queue work item where the CLR internal state-machine-box-aware path does not.
Keep that workload unchanged. Do not use private runtime APIs or weaken suspension evidence.
The queue-work-item path is a separate research question.

## Single-variable candidate

The existing connection contains only one reusable generation-tagged plain permit slot.
When another ordinary unary call is active, TryReserveDispatchCall falls back to a new
ServerRequestPermit. Expand that cache to 16 inline 64-bit states per connection (120 bytes
additional inline storage over the single long, subject to actual object layout).
No additional array object, per-call allocation, admission limit or policy change.
Use phase bits, slot-index bits and independent nonwrapping generation in the existing
long handle; keep the existing two-word ServerDispatchPermit and heap fallback when full,
retired or contested. All actual reservations and releases retain original local/global
counter and drain semantics. A stale copied handle cannot affect another slot or generation.
Compression/admission/other shapes keep existing behavior. No ABI/wire/public API change.

Extend the existing two permit tests without changing their case count: 16 simultaneous
slot rentals, 17th heap fallback, actual capacity rejection, multiple stale slot generations,
cross-thread release and duplicate disposal; response failure retains its own slot and drain
until send completion despite another active slot. Full earlier unit/generator/integration
and isolated tests remain enabled. The extra inline connection footprint, scan cost,
contention, and c1 synchronous regression are risks to measure, not assumed harmless.

## Frozen experiment

Compare against exact parent using identical schema-v2 M01 Meter-Off fixture and temporary
timing/binding-drain overlays, concurrency 8, 2,097,152 measured successful RPCs per arm.
First-stop A/A -> AB -> BA, pending then sync, unchanged 8 B/RPC allocation A/A spread,
>24 B/RPC pending savings, >=97% QPS, <=103% CPU, <=8 B/RPC sync allocation increase.
No selecting favorable windows or repeat-until-pass. Separate marked EventPipe trace;
report actual types plus original full stacks, identify permit and queued continuation separately.
No changes to the handler producer, generated result owner, workload, timing, or budgets.
This is an experimental draft, not merge qualification or exact-zero proof.


## Post-merge stack reconciliation

Historical independent evidence is frozen: ad13131fa8eb2530d6e64492635f4a9e81913f8a -> 127802583e70c0ed44dba53de54f3f3f30838d2f,
[47142968826](https://github.com/SunSi12138/SharpLink/actions/runs/47142968826) passed
64.784063 -> 32.333364 B/RPC (-50.09%), QPS +1.46%, CPU/RPC -1.02%, both AB/BA and
sync guard, 3456/3456 correctness cases. Trace: 200 -> 0 permit ticks, candidate
201 queued continuation ticks. [Paired](https://github.com/SunSi12138/SharpLink/actions/runs/47142968826/artifacts/15745588373)
and [trace](https://github.com/SunSi12138/SharpLink/actions/runs/47142968826/artifacts/15743624006).

#1064 and #1065 have since been squash-merged. PR #1066 now targets dev 65430a7e3b40b5767117bb88d35dbb2b9419a675.
The old ancestry includes overlapping ancestor changes, causing merge conflicts.
Resolve by a two-parent merge whose tree starts at the exact current dev and
reapplies only the seven original #1066 incremental files. The original parent
and merged dev have byte-identical pre-optimization permit source and permit tests;
reuse the exact previously measured candidate source/test blobs. Keep all new
dev and #1065 review tests, workflow changes and original commit history (no force push).
Update only this experiment's baseline and trace validity guard (missing RPC stack
=> INCONCLUSIVE, matching the merged #1065 reviewer requirement). Verify dev ancestry,
only one shipping source changed, identical benchmark/SDK inputs. Requalify against
the actual merged dev with the existing predeclared hosted/dedicated protocol,
32768 warmup operations per worker, unchanged long-window A/A, AB, BA and sync gates.
This is a new combination, not a rerun of the historical result. Hosted is directional.
Do not merge automatically or infer zero allocation. #1067 and the residual
attribution branch preserve their own historical pinned inputs until separately reconciled.
