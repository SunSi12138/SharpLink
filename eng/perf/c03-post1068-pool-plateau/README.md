# Post-1068 pool plateau and residual allocation boundary census

Frozen product: exact merged dev 1b9d9fe838ba38bae776023f658f135186ef8c93.
Previous evidence: https://github.com/SunSi12138/SharpLink/actions/runs/47263597468

In the previous pending c8 exact-scope arm (5,242,880 RPCs), 450 new call states
were observed, all after a donor-busy observation, with zero observed drops.
The final two windows had 2 and 3 new states; an eventual plateau is plausible,
but not established. The original independent trace found call-state allocations
during uninstrumented RPCs. Do not extrapolate the previous heavily instrumented
miss rate. The earlier exact WakeupSignal calibration established a 32-byte
late/crossing registration allocation; this experiment does not change it.
Residual 5,424-byte and 88-byte amounts recurred in different profiles.

## A. Low-perturbation pool lifetime experiment

One pending c8 runner, four fixed-order fresh processes: original product,
counter-overlay disabled, counter-overlay enabled, counter-overlay enabled
with longer warmup. Each arm has twenty equal 1,048,576-RPC measured windows
(20,971,520 measured RPCs per arm). Warmup is 32,768 RPCs/worker in the first
three arms, 131,072/worker in the fourth. No injected-tail control before any
measured RPC. Run all positive controls after the RPC series; preserve their
receipts. Same M01 physical connection, handler, drain and meter checks.

The counter overlay records actual constructor extent and bytes only on pool
miss, classifies the existing donor scan's observed busy/raced-empty/empty
miss, records dropped returns and their observed reason, and measures first
versus later-lease cached delegate creation. No per-hit atomic counters,
per-hit GC queries, lock-held allocation scopes, extra donor locks or retry.
Read all eight shard counts and monotone lifetime counters at each drained
boundary, outside the raw interval. Report cumulative created minus dropped
and difference from observed retained stock. The observations are not an
atomic global inventory: a positive difference can indicate a state not yet
retained; count inconsistencies stay visible. Confirm stock settlement before
inferring saturation. Constructor byte extent includes nested allocations.
The disabled overlay and raw arm show potential perturbation; both count-free
controls and enabled arms use identical benchmark measurement source.

Compare per-window new-state counts, late-window inventory, retained count,
drops, and allocation slope across the two enabled runs. Repeated zero new
states after verified inventory stabilization is evidence for a plateau within
the tested horizon only, not universal proof of no future miss. Recurrent
misses/drops in late windows indicate a continuing workload-linked mechanism.
A count of observed busy donors is evidence of a failed nonblocking scan,
not proof that any particular donor remained nonempty during the entire scan.

## B. Separate residual allocation boundary controls

Three additional runners: pending c1, pending c8, sync c8. Original product
only, four repetitions of each original size (32,768 and 131,072 RPCs per
worker), same fixed warmup of 32,768/worker. Three fresh processes in fixed
order:

- interleaved: original M01 control order;
- deferred: same harness/RPC order and sizes, but move the warm injection and
  all measured injected-tail controls after all RPC windows;
- quiet: deferred order plus no-RPC harness+sleep windows immediately after
  each RPC and each injection, with sleep duration rounded up from the
  corresponding RPC elapsed time. Record actual elapsed time separately.
  These are duration-matched controls, not identical runtime scheduling.

Record process-wide raw logical/tail bytes, coordinator current-thread deltas
with adjacent (not simultaneous) counter reads, GC counts by generation,
thread-pool thread count and completed work, and every raw control window.
Record warmup receipts and the order of all windows. No subtraction of quiet
or control bytes, no new strict-zero gate. A matching 5,424/88-byte observation
in a no-RPC window can narrow the cause but cannot by itself prove an object
type, stack, or complete independence from deferred RPC cleanup. A change
when injections are moved indicates possible GC/control interaction, not
automatic permission to exclude the allocation. If evidence is still
ambiguous, report the remainder and require further exact attribution.

## Invariants

Only temporary detached worktrees receive diagnostic overlays. No shipping
source, existing benchmark source, test workload, previous evidence, or
original strict-zero predicate is committed to this branch. Preserve raw
strict-zero results and explicitly mark all receipts diagnostic-only; a green
workflow does not mean zero allocation. Never subtract unassigned bytes.
Keep every raw receipt, patch and binary hash, including failed runs.
No production optimization or merge.
