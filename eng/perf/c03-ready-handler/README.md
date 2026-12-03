# C03 ready-handler owner experiment (not merge qualification)

A is the exact previously tested fused-owner candidate `7aa4a5953a2c476c97d236092cc5d162bb132de8`.
B is this branch. Previous immutable receipts:
- [fused-owner performance](https://github.com/SunSi12138/SharpLink/actions/runs/47097266993):
  pending AB/BA passed, 490.167 -> 304.458 B/RPC vs dev at that time; sync A/A stopped.
- [follow-up trace and integration](https://github.com/SunSi12138/SharpLink/actions/runs/47103122246):
  fused-owner outer dispatch state-machine ticks 1126 -> 0, remaining inner response ticks 1176,
  generated result ticks 653 out of 2041; 752 integration cases passed. Sync A/A stopped again.
  Sample counts are not exact allocated bytes or state machine miss rates.

## Single-variable hypothesis

Do not implement a second error/send state machine. The existing detached call owner can
register on the *original handler result*, not an async wrapper waiting on that result.
When ready, enter the existing AwaitDispatchRpcCoreAsync with the original completed ValueTask.
The original helper still consumes it exactly once, completes metrics, arbitrates terminal state,
handles error mapping, transfers/returns the writer, waits for response backpressure and releases
physical resources. If the response send completes inline, this async helper never suspends.
If send actually suspends, retain the existing pooled response frame and observe it as before.

Only use the ready-handler branch for the previously eligible ordinary uncompressed, unqueued,
non-cooperative payload Unary whose invocation really remains pending, whose prepared call
requires no ambient call-context snapshot, and whose ExecutionContext flow is not suppressed.
Keep old fused owner for pushed-context and other previously eligible cases; keep original
awaited dispatch for direct fixture callers, streaming, one-way, queued admission, compression,
and cooperative cancellation. Do not bypass existing registration or response error handling.

The outer read loop transfers the original binding and log scope before registering completion.
The callback flows ExecutionContext without capturing a scheduler. A completion-before-registration
race cannot reissue a state while either physical cleanup or detached scope/binding consumption
remains. No access to the owner follows registration or terminal publication. Clear the new
request-specific fields before calling the existing response helper. The cached delegate is
per owner, not per request. The state footprint increases and the new continuation can have
runtime/CPU cost; measure rather than assume.

Dedicated tests select both old and new paths with exact prepared facts and cover success,
handler failure, deadline, success/error send backpressure and a forced completion-registration
race under the original logging and AsyncLocal context. Existing tests stay enabled.

## Evidence

```sh
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj -c Release
python3 eng/perf/c03-ready-handler/run.py --output /tmp/c03-ready-handler
```

Identical M01 fixture and runner in both arms, distinct binaries and worktrees, same profile
and binding drain. A/A first, then AB and BA; no selecting favorable windows. Pending-timed
c8 uses two fixed large windows per process (524,288 completed RPCs); synchronous guard
relative to this new fused baseline uses six (1,572,864). The same thresholds as earlier:
A/A allocation spread <=8 B/RPC and CPU/QPS within 3%; each pending pair must save >24 B/RPC,
each pair QPS >=97% and CPU <=103%; sync allocation must not increase >8 B/RPC. Stop on first
failure. This does not reopen the failed dev-vs-fused synchronous protocol or imply parity
with dev. The hosted machine is only directional evidence. If the pending hypothesis passes,
collect new marked EventPipe traces independently to check the inner allocation stack.
No assertion of exact zero, production-ready parity or permission to merge without the
remaining same-head evidence including synchronous dev comparison, latency and resource
bounds, full physical tail and Trim/AOT. No generated ABI, public API, wire or budget change.
