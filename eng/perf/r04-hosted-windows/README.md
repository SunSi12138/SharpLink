# #1071 R04 / #1096: compare Retry admission at matched completion rates

Run `r04-paced-c8.yml` on a GitHub-hosted Windows runner. Its job runs
`./eng/perf/r04-hosted-windows/run.ps1`; the entry point rejects local/self-hosted
execution. Both peers use the guest's same full available affinity mask in all
arms. This is a hosted comparison, not a result from the dual-CCD Windows host.

The job exports stock `df84e3186af3559e700fb243f0c89bc9e1ad79e3` and PR
`54fe4151a812734c6d546c4da5e94e474576be89` separately. Only
`SharpLinkClient.Retry.cs` differs in product source. The net change is the same
observer rent as `6274967a..75aa0524`, on the product PR's synced dev parent.
Both builds get the same harness, not the product tree from the fixture branch.

1. **Stock chooses the rate before B runs.** Try 3,200, then 2,400, then 1,600
   logical RPC/s. At each rate, warm up 8,192 calls and measure two consecutive
   windows of 32,768 calls. Freeze the first rate where both pass every pacing
   check and P99.5 release work takes at most 80% of the slot. Stop inconclusive
   if none qualifies. Do not pick a new rate from candidate results.
2. **Measure AA, ABBA, BAAB on this runner.** Each arm uses new peer processes,
   8,192 warmups and 131,072 measured logical calls. CPU and latency come from
   the same window, not separate loads. Each batch is 64 calls: eight persistent
   workers each finish eight sequential calls and park before the next release.
   Named TCP client/server session, two real server attempts, two admission
   acquisitions and reports, first failure, one immediate custom-policy retry
   and final success are witnessed per logical call by the workload counters.
   All windows, including warmup, must start and end drained.
3. **Audit before comparing.** In each measured window require minimum 90%
   start spacing, at most 0.5% completion overruns, at most 1% rephase debt,
   max wake lag at most one interval, and effective completion rate within 1%
   of target. Overruns rephase without catch-up. All adjacent comparisons
   also require A and B rates within 1% of each other. Keep all arms even if
   an A/A or forward comparison misses a budget. A/A requires CPU within ±3%
   and both P99 and P99.9 bounds within ±10%. Candidate upper bounds: CPU
   +3%, P99 and P99.9 +10%. Read all four adjacent comparisons B/stock.
4. **Inspect the receipts.** The artifact `r04-paced-calibrated-<fixture-sha>`
   contains `summary.json`, build logs, and each peer's window receipts.
   The client's per-release ledger records due, actual start, completion, next
   due in stopwatch ticks relative to the first due. The analyzer recomputes
   spacing, overruns, unused-slot debt and effective rate, and verifies that work
   never overlaps. It distinguishes a late wake already consuming the slot
   before issue, a batch alone taking longer than the slot, both, and smaller
   delays adding up. Batch time includes both processing and any in-work guest
   descheduling; it cannot attribute that time to the 32-slot pool. Neither
   wake nor work outliers are removed. Raw histogram files are in stopwatch ticks
   (32-bit bin counts, D03 bucket layout); summary CPU is process µs/logical RPC.

An unmatched pace or unstable A/A is inconclusive. The run measures CPU and
tails at the printed completion rate, not allocation or maximum throughput.
