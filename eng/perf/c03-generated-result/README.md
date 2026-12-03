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
