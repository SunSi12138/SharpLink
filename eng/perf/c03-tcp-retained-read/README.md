# C03 plaintext TCP retained read source — prototype, not shipping

Frozen baseline: actual merged dev 6a955b662f396074195057318dedb075f9271d85
(includes #1072 after #1073). Previous attribution was on merged #1073:
[47366682951](https://github.com/SunSi12138/SharpLink/actions/runs/47366682951).
On actual .NET 10.0.15 controlled cache exhaustion reproduced 896 x 216 B
StreamPipeReader.Core pooled state-machine box extents, 64 x 80 B external
and 64 x 80 B internal callback-node extents; sequential reuse 0/64.
Actual TCP RPC identity census matched all 28 x 216 B and 1 x 80 B
observations across two 20,971,520-RPC arms. This is strong mechanism
evidence, not an exact object-allocation profiler. The Writer census
supported normal bounded growth; leave Writer untouched.

## Candidate and limitations

The prototype is compiled into a disposable worktree only. Do not merge
this evidence branch as a product optimization. The candidate selects
RetainedTcpPipeReader only on the plaintext IP/TCP connect and accept
paths. TLS, Unix-domain sockets, pipes, shared memory and direct stream
constructors keep the BCL reader. Keep ReadOwnershipPipeReader around
the new inner reader. Its successful crossing completion must consume
the private source before returning a materialized result; pending
forwarding retains the original context-aware outer builder.

A single demand-driven physical Stream.ReadAsync feeds a connection-owned
BCL Pipe, with original 16 KiB segment size and 1024 B minimum read size.
No receive pump, prefetch, extra data copy, changed socket settings,
new buffer pool, or new array preallocation. Pipe's backpressure is
disabled **inside the one-read-per-demand storage only**; the parser
continues to decide when to read or advance, allowing fragmented frames
larger than 64 KiB. This differs from a continuously producing Pipe:
there is no writer that can enqueue ahead of demand. BCL Pipe manages
segment ownership and sequence cursors; original outer completion waits
for the read to terminate physically and for AdvanceTo of a result.
Preserve caller token cancellation versus CancelPendingRead, error
identity, buffered suffix, EOF and disposal. Cancellation callbacks
are still registered per read as before; do not combine a second
optimization or claim the 80 B signature is eliminated.

Private completion source uses the single-consumer rendezvous, retained
stream continuation, direct invocation for early registered configured
await, and a retained work item for late registration. No private
runtime API, affinity in product, or runtime cache mutation. Source is
never exposed to external context-aware awaits. This remains a
substantial change to a core transport path. Pipe locking, flush and
extra cursor checks might cost much more than the tiny avoided
allocation. Added connection-owned objects are retained for the
connection lifetime; cold-start and idle-memory cost are not yet
qualified.

## Correctness gate

Run full Linux unit suite with eight additional focused cases (2408+8 =
2416), including the existing real TCP/TLS/named-pipe ownership tests.
Additional cases cover multi-segment >64 KiB examined/unconsumed frames,
partial consumption, EOF, cancel-next-read, caller cancellation and
recovery, old caller registration disposal, completion during awaiter
subscription, fault identity, close while physically pending or holding
a result, and 70,000 sequential generations across token rollover.
Run both baseline and candidate complete integration suites (773 each).
Apply the exact already-tested #1075 Prepare readiness fixture to both
integration arms only, verified by original and repaired Git blobs.
No weakened assertions or adaptive retry. Preserve full logs, patches
and exact counts. Independent cross-platform, trim/NativeAOT and
dedicated two-process performance would still be needed for a shipping PR.

## Same-host performance and site gates

Only after all correctness jobs succeed. Pending and sync, c8, warmup
32768 per worker, eight fixed repetitions at 65536 and 262144 per worker:
20,971,520 RPCs per arm. Reuse exact merged #1073 deferred positive
control overlay with original strict-zero predicate. Four physical cores
when available, tiering disabled; every window and positive control
preserved, no subtraction or adaptive warmup. Compare independent fresh
processes AA1 AA2 AB-A AB-B BA-B BA-A. AA spread <= 0.04 pending /
0.004 sync B/RPC, timing ratio within 3%; candidate QPS >= 97%, CPU/RPC
<= 103%, long and all-window allocation increases <= max(0.001 B/RPC,
corresponding A/A mean difference). These are the existing #1075 raw
non-regression gates. Hosted results are directional, not dedicated
qualification.

Independent census arms AB/BA, same workload. Exact allocating scope
counts and byte extents for inner ReadStart, wrapper ReadForward, and
candidate's physical ReadFinish. Suppress same-thread nested ReadFinish
inside ReadStart; different threads are separate allocations. These
are synchronous extents, not total exact object allocation counts.
Candidate must remove 216 B ReadStart signature AND strictly reduce
observed read scope count and bytes in BOTH orders and profiles, with
baseline target reproduced in each order. Count 80 B separately but
do not require elimination. Candidate finish is newly measured and
included in site totals, to catch moved allocations; baseline's BCL
async finish is not separately instrumentable here, making this
observed-site comparison conservative. No claim all runtime allocations
are covered. Raw uninstrumented non-regression still required.

Stop on correctness, site, or raw-performance failure. If the target
is not reproduced or A/A unstable, record inconclusive; no threshold
relaxation or retry until green. No merge, no measurement-mode change,
and no production changes in the evidence branch. Only a qualified
prototype can become a separate shipping PR; if costs outweigh benefits,
abandon rather than complicate the transport for rare runtime allocations.


## V2: final status check after unpublished arm preparation

Historical V1 is frozen at 09138c25659819034edfb028c57e92bf78838b2e.
[Run 47462130288](https://github.com/SunSi12138/SharpLink/actions/runs/47462130288)
passed 2416 unit tests, 773 integration tests per arm, and all raw
performance gates (pending AB/BA QPS -0.78%/-0.24%, CPU/RPC +0.50%/
-0.003%; sync QPS -1.58%/-2.03%, CPU/RPC +1.84%/+1.72%).
Across four site pairs, exact 216 B scopes 42 -> 0, read scopes
43 -> 33 and bytes 9152 -> 1200, but both site jobs failed the
predeclared per-order total event gate. Do not erase that decision.

[Run 47465844434](https://github.com/SunSi12138/SharpLink/actions/runs/47465844434)
calibrated 128 early registrations at 0 B and 128 late registrations
at 32 B. Four actual RPC diagnostics (83,886,080 total operations)
observed 43 exact 32 B ReadStart scopes, all in
awaiter.UnsafeOnCompleted(_resume), with aligned whole/subscope
receipts. One 80 B caller-registration scope. The two status
observation arms found 8/25 32 B registration scopes with an
already-completed receive immediately before registration, and
17/25 pending at that observation. The extra status query and
diagnostic counters perturb timing, so this is not a production
avoidable-rate estimate. No late registration impossibility claim.

V2 changes only the retained-reader's placement of its single
awaiter.IsCompleted check. Prepare the awaiter and private arm first.
If already completed, discard the unpublished arm, clear the retained
awaiter, then use the unchanged synchronous FinishRead. No callback
or private ValueTask has escaped at that point. A genuinely pending
read subscribes exactly as before. This shortens but cannot close
the race window. Arming and discarding on a synchronous completion
adds state operations, so retain the raw performance gate. No extra
status check, polling, runtime-private API or changed cancellation,
storage, socket selection or scheduler. The 80 B node mechanism is
not targeted. All original eight focused tests remain, plus three
success/fault/caller-cancellation-at-final-check tests (full unit
count 2419). Both integration suites remain 773 each.

Use identical extended exact-size counters (32, 80, 216) for both
comparison arms; separately record the retained reader's nested
subscription scope, never sum it into whole-read totals. BCL baseline
has no separately measured subscription scope. Preserve the original
raw and site gates against actual merged dev unchanged. Add separate
crossing mode A=V1 (exact pinned reader blob) and B=V2, both overlays
on the same frozen base; verify all product inputs other than reader
are identical. Same-host AB/BA each with 20,971,520 RPCs per arm,
same windows, drain and positive controls. Both orders must reproduce
V1's subscription32 scope, reduce the exact subscription32 count,
not increase subscription or whole read scope counts/bytes or
whole-read32 scopes, and preserve zero 216 B ReadStart scopes.
A missing target remains inconclusive; a failure stops the candidate.
These incremental gates supplement rather than replace the original
dev comparisons. All correctness and six comparison jobs must pass
before considering a shipping proposal. Hosted timing remains
directional; cross-platform, trim/NativeAOT, cold/idle costs and
dedicated two-process performance still unqualified. No shipping
source, strict-zero predicate or gate threshold changed.
