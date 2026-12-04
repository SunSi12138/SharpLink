# Post-1068 deeper residual allocation census (diagnostic only)

Frozen actual merged dev: 1b9d9fe838ba38bae776023f658f135186ef8c93.
All nine #1068 changed blobs were verified identical to reviewed head
c608a0ece44805d61d20f0e11c721361764082d1. Previous evidence run:
https://github.com/SunSi12138/SharpLink/actions/runs/47261792437

Prior pending c8 scoped run, 2621440 RPCs: 1271 exactly-32-byte idle wake
registration scopes, 140 ready cached-delegate misses (8960 bytes), 5 packet
writer rent allocating scopes (5440 bytes), 86904 bytes unassigned.
Independent 10485760-RPC trace contained two sampled 488-byte
ServerCallCancellationState objects at Rent in separate measured windows.
The sample count is not the object count, and neither a longer warmup
nor a sparse sample establishes that the residual is startup only.

## Questions, not production changes

1. Reuse calibrated current-thread exclusive scopes. Count actual call-state
   constructor extent, entire rent, physical cleanup, retained shard array
   allocation and retention. Distinguish local/donor hits and misses after
   busy nonempty donors, raced-empty donors or observed empty shards.
   On return distinguish successful retention and observed busy/nonfull
   versus no observed space. These are observations under the existing
   nonblocking policy, not an atomic global inventory. Count first versus
   later rental cached-delegate misses. A later miss may be first use of that
   delegate on an existing owner, not necessarily recreation.
2. Force early, late and crossing registrations on the actual WakeupSignal,
   with actual core, continuation, signal and queued work item. The crossing
   hook forces Signal after the diagnostic pre-status read and before Core
   registration; it is null during all RPC measurements. Warm each schedule
   eight times, then measure 64 repetitions. Early must have zero bytes,
   late/crossing must each allocate in all 64 registration scopes with at
   least 60 exactly 32 bytes. Preserve raw calibration receipts on failure.
   This establishes the signature at the real source, not the race frequency
   of the unmodified binary.
3. Decompose packet writer rent into new writer and activation, scope queue
   enqueue on return, and add synchronous response start/consume extents.
   Never scope an await or change the measured handler. Preserve all
   nested-exclusive bytes, unassigned remainder and boundary mismatches.

## Fixed measurement design

Same three profiles, fresh processes on each runner in order: common-overlay
original product, instrumented-disabled, exact scoped, separate ArrayPool
events. Four repetitions at 32768 and 131072 operations per worker; 32768
warmup per worker. Pending c8 also repeats the original-product raw controls
with 4096 and 131072 warmup. Existing M01 workload, raw process-wide counter,
positive controls and strict-zero predicate unchanged. Persist raw receipts,
each window's site counts, logical/tail bytes, pool branch accounting,
calibration and all unassigned bytes, build hashes, affinity and patches.
If branch counts do not reconcile or scoped bytes exceed process total, the
corresponding accounting is inconclusive. Do not infer exact global pool stock
from non-atomic observations or transfer scoped shares to uninstrumented runs.

The temporary overlays, including additional scopes inside pool locks and
the calibration-only hook, perturb timing and can alter race frequencies.
A sustained observed miss is a diagnostic lead, not yet proof of the
unmodified miss rate. Compare independent raw and disabled controls,
and previous unmodified trace; retain all runs. No shipping source changes,
performance claims, measurement redefinition, subtraction, or merge.
