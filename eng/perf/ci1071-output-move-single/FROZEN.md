# #1001 F06/C08 / #1071 CI01 · Timed intercepted output moves

Compare candidate 6df281e0 to the exact stock pins. This is not the outer
first-wait change or the inner interceptor-source change. Standard
GitHub-hosted Ubuntu x64 only, one runner/job for both builds and every
window in a method/observation profile. Do not enter the Windows queue.

## Compare true pending output, not only launch

- The generated method has Timeout(30) and two actual client interceptors.
  One real iterator emits three physical TCP items, with a fixed 2 ms
  service delay before the second and third. The same fixture observes
  the two later physical MoveNext registrations on both arms without
  awaiting or taking their result. Preserve exact ordinals, one actual
  input element for Duplex, both physical terminal counts, the same
  physical session per measured pair, and full drain.
- The client uses the same two distinct cancellable lifetime tokens on
  each arm. Compare no listener and actual AllDataAndRecorded on the
  client. Require >=98.5% true pending later moves in each timed window;
  paired fractions must match within one percentage point.
- Use one OS-visible physical core per peer if the hosted guest only has
  two, otherwise two per peer. Never place opposite peers on SMT siblings.
  Record actual affinities, topology, negotiated transport and runtime.

## Keep the controller off the worker pool

The first calibrated run hit short stalls despite spare average CPU. A same
host stock experiment at 360/s found 222 and 226 all-slots-busy offers with
the inline controller on a client ThreadPool worker; both dedicated-control
arms had zero, with worker queue peaks 32/33 versus 1. Use the tested dedicated
control for both roles, with diagnosis sampling removed. Require actual
non-ThreadPool control identity per role. The reported process CPU includes
all controller time.

Freeze 360/s with 32 slots and no backfill. The separate stock-only pilot
must deliver >=99.5%, have zero all-slots-busy offers, complete the real item
census/drain, and use at most 0.45 core per role. It cannot become a comparison
window or cause a further rate change. Do not start the candidate if stock
cannot sustain this rate.

At the selected fixed rate, each tile uses 8 s warmup, 30 s CPU and an
independent 30 s tail interval. Use four counterbalanced stock A/A pairs,
then three A,B,B,A blocks. Run both directions regardless of which is
favorable if leading stock is valid; also check the later stock brackets.
Retain raw per-role CPU (including the whole client kickoff path), raw
allocation and exact sorted tail vectors. Stock requires +/-3% CPU per
role and combined, +/-10% P99/P99.9, <=8 B/RPC allocation drift and no
invalid supply or excess occupancy. Candidate must not add >3% CPU or
>10% tail, must save max(24 B, 3x stock client drift) on client and in
total, and must not increase server allocation by >8 B/RPC.
A green workflow only means collection finished; consult batch.json.
On dev 00285c2a the timer constructor disposal and streaming pump/dispatcher
have changed. Do not pool results with the previous product comparison. The
stock-only diagnostic 47936758556 maintained pending output without reproducing
the 350+ us/RPC client kernel band in one live resident pair. The fast burst
control had no pending later moves; keep the 2 ms per-item timer here.
Every tile (including pilot) starts exactly one pinned fresh peer pair, records
its cold first call separately, warms it for 8 s, drains and observes both
exits before the next launches. All windows use the same rule; none of the
stock thresholds, deliverable admission or result criteria is relaxed.
