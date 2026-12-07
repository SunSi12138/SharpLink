# #1001 F06 / #1071 CI03 · Isolated ClientStreaming await cache

Exact stock vs the isolated-stream-receipt product commit. The shared-receipt
candidate is a different experiment: its no-listener job matched delivery, but
consecutive stock windows differed by 5.36% in server CPU. This run balances
order before candidates start and retains the original per-role gates.

- Standard GitHub-hosted Ubuntu 24.04 ARM; one runner/job for each of no listener
  and actual AllDataAndRecorded. Require four distinct OS-visible cores without
  SMT siblings, two per peer with real affinity readback. No local Windows time.
- Untimed generated ClientStreaming, two real interceptors, forced registered
  outer await, one actual streamed ordinal per RPC and exact returned ordinal.
  Preserve the TCP session, both peers' completion census and their final drain.
- Fixed 800/s, eight in-flight, no load backfill. Each resident tile has 3 s
  warmup, a 15 s CPU interval, and an independent 15 s tail interval.
  First calls, full-role CPU, native CPU points and exact tail distributions stay
  separate. Keep pacer/kickoff CPU in the full role metric.
- Stock A1/A2 in four paired blocks, alternating which stock goes first. No
  candidate peer until the complete leading A/A passes. Three subsequent blocks
  each run A,B,B,A. Combine adjacent directional tiles by actual completion
  count for B/RPC and CPU/RPC, and merge *all* raw tail samples before computing
  P99/P99.9. Separately check the two later A1 brackets. No tile selection or
  dropped failed windows. Apply +/-3% for stock CPU, 3% upper for candidate CPU
  on each role and combined, 10% tail, exact matched delivery and allocation
  floor max(24 B, 3x stock client drift); stock allocation noise <=8 B/RPC.
