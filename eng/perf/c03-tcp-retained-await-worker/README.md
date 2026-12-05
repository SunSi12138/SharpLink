# C03 retained native await mechanism (not a shipping candidate)

Frozen prior V2: `139eab5dee08921a0e9edc583416571e8047c504`, run
[47467505043](https://github.com/SunSi12138/SharpLink/actions/runs/47467505043).
The final-status move did not consistently reduce subscription allocations:
5→6, 4→5, 8→10, 18→7 (32-byte scopes). Both site gates and both
crossing gates stopped; both raw paired gates were inconclusive. Do not
retry until green or loosen those gates.

Latest dev at experiment creation: `d42cd5f499b76baf0c6a026e3c46df35db21d15f`. This branch changes only
the diagnostic project and workflow. It does not overlay any product code.

## Feasibility decision

.NET 10.0.15 `Socket.ReceiveAsync(SocketAsyncEventArgs)` forwards a
default token to a private overload. The cancellable overload used by
`Socket.ReceiveAsync(Memory<byte>, CancellationToken)` is not public for
SAEA. `CancelConnectAsync` is not a receive cancellation API. Closing
the socket would break cancel-next-read / caller cancellation recovery.
Reject direct SAEA replacement with these semantics.

Instead, transfer an already-started cancellable ValueTask to a single
connection-lifetime async Task worker. A compiler-generated configured
ValueTask await passes the runtime-native state-machine box; .NET
`ThreadPool.UnsafeQueueUserWorkItem<TState>` recognizes its trampoline and
queues that Task directly, unlike ordinary Action registration. The
request/result rendezvous uses reusable public ManualResetValueTaskSourceCore
sources. Only one worker Task is started, outside the per-request path,
with flow suppressed at startup. No runtime private APIs in the worker.

## Exact real-socket experiment

Two mechanisms (manual Action, retained native async) × early/late.
32 warmups and 128 measured receives per cell, one-byte real loopback
TCP. Each receive starts pending. A diagnostic-only reflection proxy
extracts the actual socket ValueTask source and its token. On late
registration it sends the payload and waits for the real source to
complete, then forwards the compiler-provided callback/state/flags
unchanged to the real source. Early registers before sending. Exact
current-thread allocated bytes surround only the actual
IValueTaskSource.OnCompleted call. No reflection, probe sends, spin,
result observation or JSON in that scope. The original ValueTask is
consumed once through the proxy; not separately awaited. The native
callback/state identity is compared across every generation, including
warmup. Native state must be a single stable Task instance and not
inherit caller AsyncLocal context. Every cell requires exact result,
payload, subscription and consumption census.

Acceptance: manual early 0 B, manual late 32 B; retained early and late
0 B on every measured receive; identity and semantic checks all pass.
Run .NET 10 on Ubuntu and Windows. Any other result stops or is
inconclusive; there is no aggregate-byte substitution.

Unwrapped real socket checks: 32 pending cancellation/recovery cycles
on the same socket with exact caller token; overlap/early-stop rejection;
pre-cancel; exact controlled fault identity; EOF and joined idle stop.
70,000 immediately completing handoffs exercise generation rollover
and reentrant producer/consumer behavior. Cold process-byte receipt is
directional only, not an allocation gate.

## Limits / next gate

This isolates the continuation registration mechanism, not full RPC
allocation or throughput. Reflection is exclusively in the diagnostic
proxy; forced crossing perturbs timing and cannot estimate frequency.
The worker prototype has no PipeReader, CancelPendingRead, cursor or
transport teardown integration. Its extra retained objects, startup
Task.Run and handoff CPU/latency costs are not established. A failed
physical request cannot be disposed early; the actual future owner must
cancel, drain and release before joining. If supported on both OSes,
design the demand-only retained reader integration with explicit
completion/join, physical cancellation, context, reentrant/inline
completion, and exact scope accounting (including any new handoff
allocation). Freeze the new current dev, rerun full correctness and
raw/census performance comparisons without altering strict zero or the
previous gates. Do not merge this evidence branch as product code.
