# C03 post-1068 residual allocation attribution (diagnostic only)

Frozen product: reviewed #1068 head c608a0ece44805d61d20f0e11c721361764082d1.
The connector still reported #1068 open and dev f8c8046f17c263f2632b76ba23afa18b14727087 at setup;
use the exact #1068 product, not the older dev or an unverified merge commit.
No product or benchmark source changes on this evidence branch.

Prior hosted receipt 47253726872: pending AB 0.547691 -> 0.030365 B/RPC,
BA 0.579807 -> 0.039356 B/RPC, raw strict zero FAIL. Candidate trace: one
SharedArrayPoolThreadLocalArray[] sample in 655360 measured RPCs; zero lost events
and missing stacks. This is not proof that all residual allocation is a one-time
cost, nor evidence for subtracting it.

## Fixed diagnostic design

Reuse the previous calibrated exact synchronous scope census from
762a427a779a81d5f541e316e67353ab14add0a8. Verified identical blob identities
for its ten existing non-generator product/benchmark overlay files at #1068.
Adapt the generated output registration to the actual context fallback and
owner late queue; count worker boundary signal publication/registration and
physical drain polling separately. Only temporary diagnostic worktrees are edited.
A scope covers synchronous dynamic extent (not necessarily one object), never
spans an await; nested measured scope bytes are accounted once. Retain all
unassigned bytes and inconsistent-boundary receipts. Instrumentation may alter
timing/races. ArrayPool event mode is a separate perturbing run, never a
correction factor for uninstrumented bytes.

Three independent hosted runner jobs: pending c8, pending c1, sync c8. Each job
uses fixed fresh processes, in order: original product/common harness overlay,
instrumented-disabled, scoped, array-events. Two repeats, 32768 and 131072
operations per worker per measured size, 32768 warmup per worker. Additional
pending c8 uninstrumented fresh processes use 4096 and 131072 warmup per worker.
Raw process-wide GC counts, logical/tail split, every control window and strict
zero result are retained. No changes to RPC handler, call shape, timing profile,
physical drain witness, positive controls or exact raw-zero predicate.
Record SDK, affinity, source overlay and binary hashes.

Separate uninstrumented-product EventPipe trace: pending c8, 65536 and 262144
operations per worker, four repeats, 10485760 total measured RPCs. Keep all
markers, complete sampled stacks, raw receipt and event loss evidence. Do not
interpret a sampled tick count as an exact census. Missing/empty stacks or no
RPC samples make the trace inconclusive, not a zero-allocation pass.

## Decision after evidence

- Reproducible per-call or intermittent call-path allocations (including a
  transport/pool miss that recurs with real workload) remain optimization targets.
  Confirm with site counts, causal path, raw window scaling and independent
  measurements; then evaluate a separate production candidate without probes.
- Demonstrably bounded startup, per-thread first touch, independent runtime or
  harness boundary allocations call for a separate measurement-mode experiment:
  explicit preconditioning, duration-matched no-RPC controls, physical drain,
  validated exact scopes, and raw process-wide totals alongside any new metric.
  Never subtract an unexplained remainder, suppress a genuine allocation,
  change the old zero predicate, or report rounded/thresholded zero as strict zero.
- A stable B/RPC slope alone or a flat sample alone is not causal proof. If
  attribution is incomplete, preserve the unknown category and continue diagnosis.
  Hosted receipts are directional; do not merge this diagnostic branch or
  claim release qualification. No retries to erase failed evidence.
