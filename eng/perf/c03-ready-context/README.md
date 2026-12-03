# C03: fused Unary response owner, review evidence

Relates to #1001. Production source and targeted unit tests are copied exactly from the
validated experimental head 98792b90e03ce6ab3a90fe28f89944439b32336f. This review branch starts from dev 5c93d56d990312d5b2e5853164ca4b97596a8cc0;
dev's intervening changes were benchmark, workflow and documentation only. No experimental
history, rejected independent observer implementation, or old runner is copied into dev.
The review branch includes the standalone Activity-Off console test and keeps all old assertions.

## Evidence (historical exact heads, not yet a current-dev approval)

- [First independent observer rejected](https://github.com/SunSi12138/SharpLink/actions/runs/47085063066):
  CPU +5.38%, no merge.
- [Outer fused owner](https://github.com/SunSi12138/SharpLink/actions/runs/47097266993):
  pending 490.167 -> 304.458 B/RPC, throughput +1.09%, CPU -0.47%; sync A/A inconclusive.
- [Outer trace and integration](https://github.com/SunSi12138/SharpLink/actions/runs/47103122246):
  outer state-machine ticks 1126 -> 0, sync A/A inconclusive again.
- [Final isolated qualification](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769):
  fused vs final pending 311.720 -> 133.825 B/RPC, throughput +2.18%, CPU -2.60%;
  sync guard passed against fused; all 2396 unit/isolated and 752 integration tests passed.
  Inner response sampled allocation ticks 1054 -> 0, outer 0 -> 0; generated result 663 -> 607.
  [raw paired](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15737695573)
  [raw traces](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15732918867)
  [isolated receipts](https://github.com/SunSi12138/SharpLink/actions/runs/47129624769/artifacts/15734367325).
  The earlier readiness tests failed only on Activity-Off precondition and were moved to
  real standalone processes with the same assertions; no claim that old failed runs passed.
  Existing integration warning "accept failed" also occurred in the fused baseline.
- Separate experiments are not additive exact per-component bytes. Allocation ticks are sampled.
  End-to-end strict zero has NOT passed. Generated result continuation and other server
  allocations remain. No blanket claim about other shapes, platforms, AOT, telemetry or backpressure.

## Current review

Review the two-party return-to-pool join, original exact binding/scope ownership, single
consumption, producer context restoration, deadlines, errors and actual send backpressure.
The new workflow checks source identity with the previously tested head, runs full unit/integration
and three isolated cases, then directly compares the current dev ancestor with this head.
It uses schema-v2 M01, retains #1061 Meter witness, overlays timing and binding drain in separate
temporary worktrees only, with the same fixed long-window A/A, AB, BA gates (8 B/RPC noise,
>24 B/RPC pending savings, QPS >=97%, CPU <=103%). No retry-until-pass.
Hosted timing and enumerated drain are directional; strict physical tail, stable dedicated host,
latency/retention, Trim/AOT and official CI remain review/merge requirements.
No auto-merge. The generated result experiment is a separate stacked branch, not part of this PR.

## Direct current-dev attempt and review-CI hygiene

[Run 47134109175](https://github.com/SunSi12138/SharpLink/actions/runs/47134109175)
passed full unit, isolated and integration jobs. The paired job stopped before candidate
measurement: current-dev A/A long-window allocation range 503.847824–521.516174 B/RPC
(span 17.668350 > 8). Keep that result INCONCLUSIVE; no immediate retry of this protocol.
[Raw receipts](https://github.com/SunSi12138/SharpLink/actions/runs/47134109175/artifacts/15737517891).
Official API Inventory, CodeQL, packaged Trim/NativeAOT and PR Package Smoke passed.
PR Fast reported a test-only formatting error and three historical regression jobs reported
complete-suite census mismatches (2393 vs 2380; injected 2401 vs 2388). Update the exact
expected current counts (13 new in-process cases) without changing old/focused control
counts or the strict all-pass predicate, and fix the formatting. Three separate isolated
cases still run in the evidence workflow. No production/benchmark changes in the follow-up.
The failed A/A remains a merge blocker; require an independently justified stable-host
current-dev comparison. The workflow no longer automatically reruns for count/format-only
changes; manual dispatch is available for an explicitly approved new qualification.

The subsequent PR Fast attempt [47135507408](https://github.com/SunSi12138/SharpLink/actions/runs/47135507408)
passed formatting but reached the old admitted-dispatch source parity guard, which extracted
only the new compatibility wrapper instead of DispatchRpcCore. Update the guard to examine
the real core, explicitly normalize only the exact read-loop handoff gate/call/argument,
assert the awaited wrappers pass default/disabled handoff, and retain full remaining skeleton
comparison. No production change or timing rerun. The stacked experiment remains pinned to
0a08a24c, the identical production and benchmark ancestor; do not rewrite its in-flight evidence.
