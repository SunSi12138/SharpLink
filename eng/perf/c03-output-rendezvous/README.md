# C03 output continuation rendezvous — independent experiment on #1067

Frozen merged dev f8c8046f17c263f2632b76ba23afa18b14727087, [PR #1067](https://github.com/SunSi12138/SharpLink/pull/1067).
Current-dev #1067 qualification: [47249141338](https://github.com/SunSi12138/SharpLink/actions/runs/47249141338)
32.285606 -> 0.528975 B/RPC, -98.36%, QPS -0.5123%, CPU/RPC -0.5273%;
all pending/sync A/A, AB, BA gates passed. Earlier R2 0.628305 B/RPC retained.
Strict zero not passed. #1067 review and official CI passed and the maintainer merged it. This candidate is independent; no automatic merge.
New [exact-site census](https://github.com/SunSi12138/SharpLink/actions/runs/47249422937/artifacts/15799285110):
historical R2 pending c8 2,621,440 RPCs, 1,641,648 raw uninstrumented bytes,
2,504,432 scoped total; 2,397,600 scoped bytes (95.73%) and 106,832 unassigned.
Generated output registration 38,375 pending-observed + 32,815 completed-observed
exactly-32-byte scopes = 2,278,080 bytes (90.96% of instrumented process total).
Instrumentation changes race frequencies; do not treat these as exact shares of
uninstrumented allocation. Latest trace independently identifies all four 32 B
candidate queue samples at ObserveReadyInvocation -> Core.OnCompleted.

## Hypothesis

Keep the actual generated Owner and persistent input builder unchanged. Preserve
ManualResetValueTaskSourceCore<bool> for original status/version/error and all
context/scheduler-requesting registrations. For the ordinary output registration
with ValueTaskSourceOnCompletedFlags.None only, store continuation state before
CAS-publishing its delegate. Completion first sets original Core result/error,
then atomically exchanges delegate with completed sentinel. If registration
wins, producer invokes the actual callback inline, as before. If publication
wins, register the original delegate/state on the same owner and queue it via
public IThreadPoolWorkItem, preferLocal true matching the .NET 10 late registration
path. No wrapper allocation, no synchronous late callback, no private CLR API.
The original configured awaiter and continuation flags remain unchanged. Clear
callback/state before invocation/return; never access owner after a callback can
consume and re-rent it. Existing producer/consumer lifetime join prevents
return while publication is active. Context-flow and scheduling flags keep
original core behavior. Single-consumer ValueTask contract, not support for
multiple registrations or concurrent consumption of a single rental.

Cost/risk: two additional reference fields per retained owner (nominal +16 B,
actual layout not yet measured), a second publication operation because the
Core still owns status/failure; additional token check/CAS. The extra hot-path
synchronization may outweigh the sparse allocation savings. No guarantee of
strict zero; transport and other rare allocations remain independent.

Tests: actual emitted helper on dedicated closed pool; forced early, forced late,
concurrent publish/register, 128 cases per schedule with successful result,
original fault/cancel and codec failure. Assert no inline late callback, same
producer-thread early callback, no unsafe EC flow, original result single
consumption, exact owner return and cleared callback/state. Separate early/late
FlowExecutionContext and UseSchedulingContext tests prove original core
fallback continues to schedule/flow correctly. Existing #1067 neutral/Task-
backed, identity, shutdown and collectible tests retained. Generator shape
guard checks actual work item and rendezvous, no hand-copied implementation.

## Frozen experiment

Since the entire remaining target is below 1 B/RPC, the prior >24 B/RPC minimum
saving is inapplicable. New separate driver keeps original M01 workload,
long windows (2 x 1,048,576 RPC per arm c8), exact raw-zero, original timing
band 3%, same physical-core selection and 32768 warmup. Predeclare A/A
allocation spread <=0.25 B/RPC, each AB/BA pending saving >0.25 B/RPC,
sync allocation increase <=0.05 B/RPC, QPS >=97%, CPU <=103%. Savings must
exceed maximum allowed A/A allocation spread; no weakened timing gate,
no changes to existing scripts or prior thresholds, no repeat to erase failure.
Run full generator/unit/isolated/integration before paired and separate marked
EventPipe trace. Missing stacks invalid. Do not conclude exact zero from
no sampled tick. Hosted result directional only. If gate fails, reject rather
than trade throughput for the small reduction. Review/retained-cost and
independent exact scope follow-up required before any shipping adoption.

## Parent merged during experiment preparation

#1067 was squash-merged as f8c8046f17c263f2632b76ba23afa18b14727087. Verified all 15 changed paths
and blob identities against reviewed head b8198ce73262c595913b09fd5d9ccc84c69db6d2; no shipping,
test or evidence content drift. Start this experiment from the actual merged
dev with only the original nine incremental files, preserving immutable prior
receipts. New paired/trace baseline is the exact merged commit, not old ancestry.
