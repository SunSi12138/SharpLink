# C03 experiment: detached request frame consumption

Experimental branch only. Baseline: `48c621b6f1fa30dd0795160cce4d550ca41bab1b`. Do not merge on the basis of a source inspection or a passing allocation gate alone.

## Hypothesis

The pending response continuation and generated typed response writer already have pooled frames.
The outer `DispatchRequestAsync` returns a regular Task which the read loop discards. A pooling
builder without an explicit consumer would be incorrect. Keep the outer method body and its
ExecutionContext, request scope and original binding finally unchanged. Return a pooled ValueTask;
the request loop explicitly consumes synchronous completions and registers one cached observer for
incomplete frames. The observer does not flow a second ExecutionContext or schedule user code.
A fault is consumed, including one escaping scope/lease disposal; ordinary dispatch exceptions are
still handled in the existing method. Last-resort faults now get a best-effort log instead of an
unobserved Task fault. Cancellation is contained as before.

The observer's cache is bounded (32 stripes, 16 slots each); misses allocate. Neither cache entries
nor a completed observer retain the server or ValueTask. Return uses the original renting stripe;
the GetResult call, including failure, precedes cache publication. The callback is allocated once
per observer. The registration call may race completion: it never accesses the observer after
handing the callback off. Built-in pooling does not promise a hit at every concurrency or on every
thread; the extra registration and cache operations can cost CPU. No blanket zero claim follows.

This changes the private dispatch return type for all shapes, not just Unary. A Task bridge exists
only in the unit fixture. No ABI or wire change. Existing request scope, payload lifetime,
generation/lease and cancellation tests are required; full streaming, OneWay, admission,
backpressure and shutdown regression plus AOT/Trim remain required before adoption.

## Local experiment

On a clean checkout of this branch, use the pinned SDK, installed .NET 10 runtime, quiet host and
local TCP loopback:

```sh
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj -c Release
python3 eng/perf/c03-detached-dispatch/run.py --output /tmp/c03-detached-c8
# Independent c1 run, only when the c8 comparison warrants it:
python3 eng/perf/c03-detached-dispatch/run.py --concurrency 1 --output /tmp/c03-detached-c1
```

The experiment adds timing to the existing M01 runner and overlays **only that runner file** on A;
both products are built in separate worktrees. The harness counts true handler registration,
publication and result consumption, exact process-wide bytes, logical and enumerated physical
drain, correct values, no-RPC and positive allocation controls. CPU and wall-clock reads sit outside
the precise allocation interval; total process CPU includes both peers. All raw JSON, logs, source
and binary digests, and CPU/SDK information remain in the output. Large windows use 8192 x 4
operations per worker, with two repeats and two fresh processes for A/A. Both long windows in every
process are retained. The small windows are retained too, not used in the timing comparison.

Frozen preliminary decision: A/A spread <= 8 B/RPC, QPS and CPU ratios within +/-3%; if not, stop
before any candidate window. Each pending A/B and reversed B/A pair must save strictly more than
24 B/RPC; each pair QPS >=97% and CPU <=103%. For synchronous guard, no material (>8 B/RPC)
allocation increase and the same timing bands. First failure stops, no resampling. These are
measurement discrimination bands, not permission to merge a repeatable regression. Only after
pending passes run the synchronous guard. Hosted virtual machines are a directional control; a
quiet pinned production-representative machine and latency/CPU/throughput/owner validation are
needed for final acceptance.

M01 proves its enumerated owner set, not exact outer binding release, observer return or TCP
receive advancement. Even strictZero in its receipt is not proof of whole-path zero here.
For the next qualification add independent physical-tail proof (including original binding and
observer/source consumption) and separate EventPipe allocation attribution with verified PE
lowering. Do not insert an always-on allocation/observer counter into a measured shipping hot path.
Keep `--require-zero` for a fully qualified scope with valid exact raw zero controls; do not subtract
harness allocations or use sampled allocation ticks as exact bytes.

Status at creation: source-only candidate, actual build, correctness and performance unverified.
Historical rejected C03 state-shrinking experiments and the Runtime Async opt-in decision remain
unchanged. No merge, publication or budget change is requested.
