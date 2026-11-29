# P01 validation-only exact-dev fixed-rate A/A

Prior hosted [no-RPC calibration](https://github.com/SunSi12138/SharpLink/actions/runs/46282654266)
passed with 6/65,536 late, and [one hosted exact-dev TCP cell](https://github.com/SunSi12138/SharpLink/actions/runs/46283471922)
passed with 86/65,536 late. Neither result is reused as an eligibility token.
Repeat the positive sender pause and 65,536-ID no-RPC calibration on this job's
fresh VM, independently reconcile both raw streams, and bind the successful
decision to the same job run/attempt/boot and digests. Workflow success alone
can coexist with ineligible control or stopped A/A; inspect JSON gate fields.

Only the existing validation branch `codex/1001-p01` and this workflow trigger
the job. Its parent must have the exact dev tree `4778934708fb32429087652b299a1c205bf9a055`
descending from `2bc6e9f76e4990b7bafbee9196f69deb79bfe409`. All binaries are built
normally with NuGet audit from a separate clean checkout of that exact dev, with
no candidate source, build, or arm. The no-RPC pacing and generated RPC source
and operation semantics are unchanged. A compile-time TCP-only recorder adds
process CPU and precise managed allocation counters after the scheduling header
and before epoch, through physical drain; it excludes the separate issuer and
post-window raw serialization. The no-RPC launcher does not compile this recorder.

Keep the prior pins and budgets: issuer CPU0, receiver/TCP CPUs1–3, .NET 10.0.15,
4,096-byte nonblocking pipe, eight 8-item queues and one active call per physically
distinct session, ≥98% offered completions per second, zero drops/misses/timeouts/
faults/cancelled, and ≤1% actual starts >2 ms late; >40 ms pre-start is a miss,
RPC timeout 2 s. The earlier VM exposed 0–1 and 2–3 as SMT sibling sets; the
current sibling map is recorded and no reservation is asserted.

If fresh no-RPC is eligible, run the four fixed same-binary pairs in `aa-plan.json`:
R/C, C/R, C/R, R/C, each process exactly 65,536 IDs at 1,000/s through the
actual generated tracked route with all eight sessions and drain validated.
At the first hard workload/receipt failure, preserve all completed/failed cell
raw data and stop before another window. An incomplete A/A cannot establish
uncertainty. With eight eligible windows, require all per-pair absolute drift
≤2% for throughput through drain, receiver CPU/RPC and both actual-start and
scheduled-to-success P99, plus ≤4 managed B/RPC. Keep every valid row regardless
of sign/numeric drift. Also report all-terminal P99 (no hiding failures behind
successful-only P99s).

This is a bounded low-rate baseline A/A feasibility cell. It is not the
saturated/high-rate qualification, gives no candidate A/B, and cannot clear
merge. Raw offered/terminal clocks and build/setup logs upload on failure too.
