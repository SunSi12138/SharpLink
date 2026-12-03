# Follow-up evidence: fused C03 owner, exact product unchanged

The product is exactly the previously tested candidate `7aa4a5953a2c476c97d236092cc5d162bb132de8`,
with baseline `48c621b6f1fa30dd0795160cce4d550ca41bab1b`. No product or benchmark source change in this
follow-up branch. The previous [run 47097266993](https://github.com/SunSi12138/SharpLink/actions/runs/47097266993)
has immutable prior evidence: 2,386/2,386 unit tests passed, true-pending c8 AB and BA passed (each
524,288 measured successful RPCs), 490.167 -> 304.458 B/RPC averaged by count, and the synchronous
A/A failed on CPU (+3.52%). No synchronous candidate timing was recorded then. Preserve that
failure, do not retry the same command or classify that run as passed.

## Independent synchronous guard

`run_sync_guard.py` is a new measurement protocol: six fixed repeats at both M01 window sizes per
fresh process (1,572,864 successful RPCs across the six large c8 windows), rather than two. This
reduces short-window sampling sensitivity; it does not establish a quiet host. All raw windows
are retained, only the predetermined large windows contribute to the reported ratios. Record
the pinned logical CPU topology and SDK/runtime. Both arms use identical timed runner and exact
binding-borrower drain fixture, distinct binaries/worktrees, separate processes.

Only sync-timed is tested in this job: no rerun of the passed pending evidence. A/A first, then AB,
then BA. Keep the original thresholds, including 8 B/RPC spread and 3% CPU/QPS A/A bounds, at most
8 B/RPC increase on synchronous comparisons, QPS >=97% and CPU <=103% for each comparison.
First failure stops with raw evidence. New result cannot retroactively qualify prior A/A.
Hosted virtual machines are directional, not proof of production-machine parity.

## Separate diagnostic allocation traces

`run_allocation_trace.py` runs the same Release M01 true pending fixture in separate traced
processes (A and B), with the same product and benchmark inputs. The standalone reader uses
pinned Microsoft.Diagnostics.Tracing.TraceEvent 4.0.0 and dotnet-trace 10.0.750501; neither is a
shipping dependency. Keep raw .nettrace, receipt, marker order, full sampled allocation stacks,
type names and object sizes and separate summaries. Validate original binding drain, result
counts and registration/publication/consumption proof, every start/logical/drained marker and
reported event loss. Exclude the first two warmup windows and separate harness controls and
logical/tail windows. Categorize by sampled object type before classifying by stack. Trace
allocation tick counts are not exact allocated bytes, miss rates or per-frame costs; do not
use traced timing or bytes in the untraced performance gate.

## Additional functional control

Run the existing Linux integration suite independently. It covers public transports and broader
RPC shapes, not all target runtimes or release qualification. No API, ABI, wire or allocation
budget changes. Final production acceptance still requires meaningful untraced timing, latency,
physical-tail proof, sustained resource bounds and platform/Trim/AOT qualification. Do not merge
automatically.
