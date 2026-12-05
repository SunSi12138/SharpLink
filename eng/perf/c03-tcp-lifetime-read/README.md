# C03 V4: lifetime compiler await for cancellable TCP receive

Frozen actual merged dev: d42cd5f499b76baf0c6a026e3c46df35db21d15f (#1076).
No shipping changes: the code and tests in this directory are overlays
on detached disposable worktrees. V1 exact source is pinned to
09138c25659819034edfb028c57e92bf78838b2e (reader blob
af2a81ea09726f5403d9198a96ecff7747a724ea); the transport selection
inputs are verified unchanged since its original dev base. Compare
both readers on the same new dev to avoid measuring #1076 as a
candidate improvement. Do not merge the evidence branch.

## Prior evidence and selection

V1 [47462130288](https://github.com/SunSi12138/SharpLink/actions/runs/47462130288)
passed correctness and raw throughput but failed exact site-count
gates: 42 to zero 216 B scopes, new 32 B subscription extents.
V2 [47467505043](https://github.com/SunSi12138/SharpLink/actions/runs/47467505043)
did not reproducibly reduce 32 B occurrences, both exact site and
incremental gates failed, raw A/A unstable. Keep V2 rejected.
V3 [47472451555](https://github.com/SunSi12138/SharpLink/actions/runs/47472451555)
showed public SAEA receives have zero measured start extents but
no recoverable cancellation on Linux/Windows. Do not change
cancellation, close the socket to cancel a normal read, or invoke
private runtime APIs. Read/close audit and alternative mechanism
are recorded on evidence/c03-lifetime-receive-await.
[47474383253](https://github.com/SunSi12138/SharpLink/actions/runs/47474383253):
both platforms .NET 10.0.15, controlled manual early/late 128 each
0/32 B, compiler lifetime worker early/late 128 each 0/0 B and
same exact state object/Task, 8192 real reads with zero measured
start/submit extents, 64/64 canceled-read recovery. These are
mechanism calibration, not complete RPC allocation or performance
qualification.

## V4 candidate

Keep V1's Pipe-owned segment storage, one-read-per-demand,
16 KiB minimum segment, 1024 B GetMemory size hint, partial
frame/EOF/AdvanceTo behavior, caller cancellation registrations,
internal cancellation source, outer ReadOwnershipPipeReader and
plaintext IP/TCP-only factory selection. Do not change TLS, Unix,
named pipe, direct stream or shared memory paths. Retain synchronous
socket completion fast path. Only pending physical ValueTasks
are transferred to a single lifetime async Task worker via the
same single-reader/writer unbounded Channel mechanism as calibrated.
No extra read or prefetch. The outer ownership barrier bounds
commands: the current physical read must be consumed and the
result advanced before another read; a reentrant consumer can
queue one command while the old worker is publishing. The worker
awaits actual socket ValueTask with stock compiler builder;
no manual socket Action registration or private runtime access.
Clear the read ValueTask before publishing, and do not use any
old-generation state after publication. The existing private
ReadCompletion rendezvous handles the one consumer result.

Start the worker once using Task.Run under suppressed context flow,
so it does not capture the creator's AsyncLocal graph or inherit
a request context through an inline first submission. This incurs
connection startup allocation/scheduling and a retained task/channel
cost, not measured as a per-RPC saving. On completion, after the
outer reader has joined physical IO and result ownership, complete
the command channel and await the worker before reclaiming storage.
The stream remains connection-owned. No terminal cancellation or
output-close ordering change. Task.Run is only a one-time worker
start, not a per-read work item or a dedicated thread.

## Correctness gates

Linux full unit 2409 + 11 focused = 2420 exact tests, and both
full integration suites 773 each. Use exact previously verified
#1075 Prepare readiness fixture repair in both integration arms,
not in production. Windows runs 11 focused worker tests and 17
existing real-transport ownership tests. Keep all original product
tests unchanged. Preserve eight V1 focused scenarios; two private
prototype tests now await the result rather than assuming immediate
completion after physical callback, since handoff can be queued.
A physically synchronous stream read still returns synchronously.
Test success, error identity, caller cancellation and fresh reads,
64 KiB+ fragments, retained buffer during close, terminal canceled
result AdvanceTo, 70,000 generations, no prefetch, idle worker join,
reentrant submit during publication, and isolated execution context.
No ignored failures, skipped tests or relaxed correctness counts.

## Raw and site-count gates

After all four correctness jobs pass, execute six independent
Linux same-host jobs (Pending/Sync x paired/census/crossing).
Use the original fixed stability harness and strict-zero predicate,
c8, warmup 32768 per worker, eight repeats of 65536 and 262144
per worker, 20,971,520 RPCs per arm. Preserve every window,
positive controls, physical drain receipts, affinity and actual
runtime. No GC forcing, subtraction or adaptive warmup. Raw
paired AA1 AA2 AB-A AB-B BA-B BA-A vs dev; unchanged A/A
allocation spread 0.04 pending / 0.004 sync and 3% timing band,
candidate QPS >=97%, CPU/RPC <=103%, both allocation means
nonregression within predeclared max(0.001 B/RPC, A/A mean
difference). Hosted results directional; no retry until green.

Separate exact synchronous scope census AB/BA vs dev and vs
V1. Same 32/80/216 histogram for all variants. Original inclusive
readStart, readForward and independent readFinish totals are
unchanged. Count the original V1 manual subscription or V4
command handoff as nested extents only; never add them to
inclusive totals. Count V4 worker WaitToReadAsync entry and
TryRead outside readStart, and both variants' inner AdvanceTo
outside readStart as additional disjoint extents. If worker
runs inline during submission, encompassing readStart already
includes it. The async readFinish extent begins after the
compiler await returned and ends before result publication.
The compiler-generated registration, GetResult, and idle await
resumption are not separately measurable by these synchronous
probes; no exact full-object census claim. Uninstrumented raw
process counters are independent and preserve all residual
allocation. Report all newly observed extents; no assumption
that an absent manual subscription means no allocation.

For both dev AB/BA, reproduce 216 B target, remove its measured
signature, strictly reduce original read scopes and bytes AND
expanded observed read scopes and bytes. For both V1 AB/BA,
reproduce 32 B subscription target, require its absence plus
strict reduction in original AND expanded whole-read 32 B
scopes, preserve zero 216 B scopes and no increase in original
or expanded total allocating scopes/bytes. The previous
incremental and dev gates are preserved/strengthened, not
replaced by a reduction in average bytes. A missing target is
inconclusive; a failure stops advancement. Independent
performance, NativeAOT/trim, macOS, cold startup/idle memory,
context lifetime and dedicated two-process qualification would
still be needed for a shipping PR. A worker handoff cost that
exceeds the avoided rare allocations is a reason to reject V4.
