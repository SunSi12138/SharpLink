# C03 call-state pool contended donor retry

Frozen parent: actual merged #1070 dev 06c83d9e34a377cb9bf6572cdf484b1c036fba44.
The experiment was prepared while #1070 was open. Its eleven changed blobs were
verified identical to reviewed head adc5989291e375170e6ddcad0619d401ff6493c4; the merged
commit changes exactly the same eleven paths against #1068. This branch now
includes the merged dev as an ancestor. The earlier stacked run is preserved:
https://github.com/SunSi12138/SharpLink/actions/runs/47276967862 .
Only the call-state pool rent path changes against actual merged dev.

Evidence: [deep census](https://github.com/SunSi12138/SharpLink/actions/runs/47263597468)
and [pool plateau](https://github.com/SunSi12138/SharpLink/actions/runs/47267920708).
In the low-perturbation long run, 385 and 402 new call states appeared during
20,971,520 measured pending c8 RPCs per arm, all with an observed nonempty busy
donor, with no dropped returns. The latter arm eventually had six zero-new-state
windows, but the former was still creating states. Constructor extent 568 B;
cached delegate 64 B when first required. The ordinary sampled trace had
independently found the actual state constructor. Do not assume indefinite
growth or treat instrumented rates as production rates.

## Candidate

Preserve local lock and nonblocking first scan. Remember only observed
nonempty donors whose TryEnter failed. If the entire scan misses, revisit
that fixed set once under one gate at a time. Do not lock an observed-empty
donor during the second pass, nest shard gates, introduce a global lock,
change retention caps, or alter lease generation, cleanup, and return.
A donor may be empty when the gate is acquired; continue scanning, then
allocate if none supplies a state. The number of revisits is bounded by seven,
not their wall-clock waiting time. Waiting on a descheduled lock holder is
a new potential tail-latency and throughput cost. The isolated test seam
runs only on the slow path outside gates. Existing tests retained, three
new tests force contention/recheck and the fast alternative-donor path.

## Frozen qualification

Separate original-product M01 performance and instrumented attribution jobs.
For each pending/sync c8 profile, fresh processes AA1, AA2, AB-A, AB-B, BA-B,
BA-A, four repetitions of each original window size (32768 and 131072 per
worker), warmup 32768 per worker. Original control order, binding drain,
raw process allocation and exact strict-zero predicate unchanged.
A/A allocation spread <= 0.040 B/RPC pending or <= 0.004 sync; timing
ratios within 3%. Each pending AB and BA mean saving must exceed 0.001
B/RPC and the observed A/A mean difference. Sync is a non-regression
control (no tracked call-state rents in this profile); increase must be
no greater than max(0.001 B/RPC, A/A mean difference). Each QPS >=97% and
CPU/RPC <=103%. All arms retained even on inconclusive/failure. Hosted
evidence directional only; a dedicated host is required for qualification.

Independent site census: identical rare constructor/return-drop/cached-delegate
counters in detached temporary A/B worktrees, no counter on successful pool
hits or inside a shard gate. Fresh processes AB/BA, eight repetitions of
both sizes, 10,485,760 measured pending RPCs per arm. Record cumulative
counters, per-window deltas and eight-shard inventory at drained boundaries
outside the raw allocation interval. Nonsettled inventory means inconclusive;
both orders must show fewer new states and constructor bytes without more
drops to support site savings. No subtraction of probes or residual bytes.
Instrumented bytes/QPS cannot be used for the uninstrumented decision.

Keep all receipts, exact source overlays and build hashes. Full unit and
integration suites and four historical regression workflows retain exact
test counts. No changes to WakeupSignal, measurement mode, cached delegate
implementation, or public API. No auto-merge.
