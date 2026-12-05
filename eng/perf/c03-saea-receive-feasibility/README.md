# C03 V3 decision gate: public SocketAsyncEventArgs receive

No shipping code or benchmark modifications. Frozen latest merged dev:
d42cd5f499b76baf0c6a026e3c46df35db21d15f (#1076). Prior prototype V1
09138c25659819034edfb028c57e92bf78838b2e and rejected V2
139eab5dee08921a0e9edc583416571e8047c504 remain immutable evidence in
the preceding experiment branch. V2 [run 47467505043](https://github.com/SunSi12138/SharpLink/actions/runs/47467505043)
passed 2419 unit tests and 773 integration tests per arm, failed both
site gates and both incremental gates, and both raw lanes were
INCONCLUSIVE_AA. Direct V1/V2 32 B subscription extents 35 -> 28 overall,
three of four pairs worse; no repeatable incremental saving. Do not
select V2 or relax the original gates.

V1 removed the 216 B extents; [run 47465844434](https://github.com/SunSi12138/SharpLink/actions/runs/47465844434)
located all 43 observed 32 B startup extents in socket continuation
subscription. A retained SAEA can install its completion handler before
issuing native IO, avoiding that particular late subscription.

## Blocking contract

In the actual [.NET 10.0.15 Socket source](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Net.Sockets/src/System/Net/Sockets/Socket.cs)
(around ReceiveAsync), public ReceiveAsync(SocketAsyncEventArgs) delegates
to a **private** ReceiveAsync(SocketAsyncEventArgs, CancellationToken)
with the default token. The public [reference surface](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Net.Sockets/ref/System.Net.Sockets.cs)
offers cancellable memory-based receive but no public cancellable
event-args receive. [SocketAsyncEventArgs](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Net.Sockets/src/System/Net/Sockets/SocketAsyncEventArgs.cs)
CancelConnectAsync only affects Connect; Dispose defers cleanup while
an operation is in progress, not a receive cancellation API.

Current public SharpLink transport tests require a genuinely pending
read to be canceled by the caller's token, preserve that token identity,
physically terminate, release ownership and permit another read on the
same connection. CancelPendingRead must return a canceled ReadResult,
not permanently close the receive side, and completion waits behind
physical termination and consumer AdvanceTo. Closing or shutting down
the socket on ordinary read cancellation violates that contract.
Publishing a synthetic canceled result while a native receive still
owns its buffer violates the physical ownership invariant.

No reflection invocation of private receive methods, UnsafeAccessor,
P/Invoke, closing-on-ordinary-cancel, detached pending receive, hidden
prefetch, or change to public transport semantics. Do not implement a
shipping replacement until there is a sound cancellation mechanism.

## Independent actual-socket feasibility receipt

Build an isolated net10.0 console on Linux and Windows with the repository
SDK/runtime action. All code uses public APIs; no benchmark overlay or
product references. Report actual runtime and assembly informational
version, public overload inventory, and exact raw per-iteration extents.

* Reproduce 128 early and 128 forced-late NetworkStream registrations
  after 32 warmup pairs; measure only UnsafeOnCompleted on the initiating
  thread. Verify pending start, registration status, single callback,
  payload and exact 0 B/32 B signature.
* Install a single SAEA Completed handler and reuse the same event args
  for 4096 pending and 4096 prebuffered receives after 256 warmup pairs,
  using the same 16 KiB memory. Record exact SetBuffer and ReceiveAsync
  current-thread allocation extents separately, actual pending status,
  callback counts and payload. A prebuffered receive may still pend;
  record actual rather than assert immediate. These extents are not
  process-wide allocations, complete async-path allocations, or RPC
  performance measurements. No claim of zero total allocation.
* Cancellable NetworkStream control must physically complete a pending
  receive on caller cancellation with original token identity, then
  receive a fresh byte on the same socket. Attempt CancelConnectAsync
  and Dispose on actual pending SAEA receives in independent socket
  pairs. Observe for a bounded no-data window, then send a byte and
  require completion of the original receive with that byte and
  subsequent fresh read on the same socket. The successful original
  receive, not the timeout alone, is the negative cancellation witness.
  Socket close is a positive destructive termination control; require
  exactly one completion without payload and rejection of subsequent
  receive. All callback subscriptions and IO are physically drained
  in successful cases. Keep failures and inconclusive results.
* Receipt status PUBLIC_SAEA_CANCEL_CONTRACT_BLOCKED denotes successful
  diagnostic reproduction, not production validation. Any unexpected
  public overload, calibration, correctness or cancellation result is
  inconclusive. Actual allocation histograms remain independent of the
  cancellation gate.

## Next decision

Preserve V1 only as a rejected candidate. A terminal-only internal session
receive path with exclusive ownership and explicit terminal cancellation
may be feasible, but would be a different design: it must not replace
the cancellable public reader, must cover negotiation and shutdown ordering,
and requires a separate ownership/cancellation audit and user decision.
No such contract change is made here. The expected benefit is only rare
low-frequency extents, so do not trade away reusable cancellation or
buffer ownership for a passing allocation measurement.
