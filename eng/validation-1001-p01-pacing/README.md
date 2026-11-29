# P01 same-run exact-dev and exact-candidate fixed-rate comparison

One read-only job on existing validation branch `codex/1001-p01`. Its parent
must have exact dev tree `4778934708fb32429087652b299a1c205bf9a055`, descending
from `2bc6e9f76e4990b7bafbee9196f69deb79bfe409`. Build both arms before any
measurement using clean separately verified worktrees and normal NuGet audit.
The candidate patch must produce reviewed tree
`c13129ed7922b1757cafbb36df0e79eb5e3076e3` (archived `f36218b`).
Target processes get identical generated fixture/dependencies except the two
exact built `SharpLink.Server.dll` contents. Recorded hashes, loaded Server path,
source trees and generated cancellation stubs are checked.

Do not reuse former [no-RPC](https://github.com/SunSi12138/SharpLink/actions/runs/46282654266)
or [exact-dev TCP](https://github.com/SunSi12138/SharpLink/actions/runs/46283471922)
eligibility. A fresh same-job positive pause plus 65,536-ID, 1,000/s no-RPC
calibration, independent raw replay and run/attempt/boot guard remain required.
Issuer CPU0, receiver/TCP CPUs1–3, .NET 10.0.15, 4,096-byte nonblocking pipe,
eight 8-item queues, one active call per physically distinct tracked session,
≥98% offered completions per second, zero dropped/missed/timeouts/faults/
cancelled, no more than 1% actual starts >2 ms late. A >40 ms pre-start delay
is an explicit miss; RPC timeout 2 s. The VM may report SMT siblings 0–1 and
2–3; capture current maps and do not assume physical reservation.

Run four fixed same-binary dev A/A pairs, then eight AB/BA pairs alternating
order within the **same job and runner**. Every window is 65,536 real offers
at 1,000/s, through the same generated tracked path and eight stable sessions.
Validate hold proof, all IDs, clocks, loaded binaries/applicable MVID and
physical drain; never discard/retry outcomes. Exact CPU/managed-byte counters
measure the receiver and TCP process from header/pre-epoch through drain;
exclude the independent issuer and raw serialization. The four A/A pairs
require maximum absolute drift ≤2% for achieved throughput, CPU/RPC and both
actual-start and scheduled-to-success P99, and ≤4 B/RPC. Hard workload and
receipt failures stop subsequent windows and keep partial raw. **Numeric A/A
failure alone does not stop the frozen exploratory A/B**.

Report raw per-arm/pair metrics and fixed-seed paired bootstrap 95% uncertainty.
For a qualified fixed-rate cell the A/A gate must pass, ratio lower bound for
achieved throughput ≥0.98, upper bounds for CPU and both P99 ≤1.02, and upper
bound for managed bytes change ≤−16 B/RPC. If A/A was noisy, completed A/B
remains explicitly exploratory, regardless of effect or interval sign. Any
hard incomplete A/B provides no inference. Report scheduled-to-any-terminal
P99 besides success-only tails to expose losses. Green workflow ≠ gate pass.

This is a bounded low-rate c8 cell for local benefit/direction, **not saturated
capacity or high-rate tail qualification**, other-platform performance, or
merge evidence. Preserve every raw artifact and log before forward-restoring
the validation branch to exact dev.
