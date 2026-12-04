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
