# P01 validation-only exact-dev TCP

The prior [hosted no-RPC run](https://github.com/SunSi12138/SharpLink/actions/runs/46282654266)
reconciled 65,536 IDs at 1,000/s with six late starts, no loss and a positive pause.
That result is not reused to authorize TCP. Run the same positive control and the
same baseline eligibility on this job's fresh VM first; independently replay their
raw IDs and check source/binary digests. The analyzer can complete successfully
while `eligible=false`. A green GitHub job alone means neither pacing eligibility
nor RPC success.

Only the existing validation branch `codex/1001-p01` and this workflow file trigger
the job. The validation commit's immediate parent can be an ordinary forward
restoration commit, but must have the exact dev tree
`4778934708fb32429087652b299a1c205bf9a055` descending from dev
`2bc6e9f76e4990b7bafbee9196f69deb79bfe409`. Source is built with normal Package/NuGet
audit from a separate clean worktree of that exact commit. The hosted no-RPC
`plan.json`, issuer/pipe source and driver from the prior run are byte-identical.
A GitHub run/attempt/boot and raw digest guard prevents replay of a stale
calibration. Nothing builds or runs a pool candidate.

The same logical pin is reproduced (issuer CPU 0, receiver/client/server 1–3).
The prior VM exposed logical sibling sets 0–1 and 2–3, so the issuer can share
the same reported core as receiver CPU 1. Capture current maps and cgroup; do not
claim verified physical reservation. No SDK/GC/operation/queue limit changes:
.NET 10.0.15, 4,096-byte nonblocking pipe, eight 8-item queues, one active call
per real session, 2 ms late, >40 ms prestart miss, 2 s request timeout, no more
than 1% late, zero dropped/missed/timeouts/faults/cancelled, at least 98% offered
completion rate.

If no-RPC passes, run exactly one 65,536-ID baseline-only TCP cell at 1,000/s.
A real generated tracked handler verifies eight separate physical sessions and
holds each pending once during setup, confirming one tracker per session. No
reflective substitute in the measured workload. Every offered ID records
issue, ingress, actual start and terminal (all fault/drop classes included);
steady/end physical drain is required. Verify the actual loaded server DLL,
trace all raw rows against clock/schedule, and report both actual-start
successful P99 and scheduled-to-success/all-terminal P99. At most one cell, no
same-binary uncertainty, no A/B, no throughput/tail qualification and no merge
evidence. This low rate tests pacing and the route, not high-load capacity.
Raw artifacts and logs upload even if verification fails.
