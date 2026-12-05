# C03 terminal receive audit and lifetime compiler-await alternative

Actual merged dev: d42cd5f499b76baf0c6a026e3c46df35db21d15f (#1076).
No shipping or benchmark changes. Prior [SAEA gate 47472451555](https://github.com/SunSi12138/SharpLink/actions/runs/47472451555)
confirmed on Linux and Windows .NET 10.0.15 that all 8192 direct SAEA
receive-start/SetBuffer extents were zero, but neither disposing SAEA
nor CancelConnectAsync canceled pending receives; socket close canceled
and destroyed the connection. Public cancellable memory receive worked
and recovered on the same socket. The direct SAEA replacement is blocked.

## Source audit (frozen dev)

* Client handshake:
  [SharpLinkClient.Lifecycle.cs](https://github.com/SunSi12138/SharpLink/blob/d42cd5f499b76baf0c6a026e3c46df35db21d15f/src/SharpLink.Client/SharpLinkClient.Lifecycle.cs#L198-L238)
  links connection attempt and handshake timeout; failure is mapped
  to the caller token, timeout or connection closed; cleanup disposes
  that session. Its input ReadAsync at line 368 uses the handshake
  token. Handshake finally advances buffer.Start, and if finished
  examines only buffer.Start, preserving any pipelined suffix.
  Single, static cluster, dynamic cluster and session replacement
  connect paths all call the same CompleteHandshakeAsync.
* Client request/response receive loop: Lifecycle.cs lines 475-656
  uses sessionCts linked to shutdown, not individual RPC cancellation.
  ClientConnection.Fail (lines 307-347) sets Closed and cancels
  connection lifetime; DisposeAsync (617-635) fails calls and disposes
  session. Individual request cancellation sends protocol cancel or
  retires a pending operation, not a socket receive cancellation.
* Server handshake:
  [SharpLinkServer.ConnectionLifecycle.cs](https://github.com/SunSi12138/SharpLink/blob/d42cd5f499b76baf0c6a026e3c46df35db21d15f/src/SharpLink.Server/SharpLinkServer.ConnectionLifecycle.cs#L110-L142)
  links connection and handshake timeout, stops on timeout or rejected
  auth, joins cleanup. SharpLinkServer.Handshake.cs line 25 reads with
  that token; finally advances preserving pipelined suffix.
* Server request receive:
  [SharpLinkServer.RequestLoop.cs](https://github.com/SunSi12138/SharpLink/blob/d42cd5f499b76baf0c6a026e3c46df35db21d15f/src/SharpLink.Server/SharpLinkServer.RequestLoop.cs#L92-L114)
  uses ServerConnectionState.ConnectionToken linked to force-stop.
  Remote Cancel dispatches request-scoped state, not receive cancellation.
* Both handshake and request loops are one logical consumer, but there
  is no explicit private terminal-only receive ownership API today.
  RpcSession.Input forwards _transport.Input, and its constructor
  validates that public reader. ITransportConnection and public
  built-in connect/accept methods expose the reader. Custom factories
  and listener wrappers must keep their existing semantics.
* [ServerConnectionState.CloseCoreAsync](https://github.com/SunSi12138/SharpLink/blob/d42cd5f499b76baf0c6a026e3c46df35db21d15f/src/SharpLink.Server/ServerConnectionState.cs#L338-L383):
  MarkDraining, cancel connection, BeginShutdown, CancelPendingRead,
  join read loop, then Session.DisposeAsync.
  [RpcSession.DisposeAsync](https://github.com/SunSi12138/SharpLink/blob/d42cd5f499b76baf0c6a026e3c46df35db21d15f/src/SharpLink.Runtime/RpcSession.cs#L563-L616)
  cancels session token, stops and joins pump, then disposes transport.
  Fault path lines 533-559 also starts transport disposal; special
  IQuiescentPumpFaultDisposal is explicitly scoped to physical output
  quiescence, not a general abort. SendPump FlushAsync uses session
  lifetime token, and its stop join includes terminal ownership cleanup.
  TransportConnection completes writer, reader, then stream. Outer
  ReadOwnershipPipeReader waits for physical read and AdvanceTo before
  returning pooled segments.

Conclusion: the audited four internal read phases use terminal tokens
when they cancel. This is necessary, but insufficient. Replacing
cancellation with Socket.Dispose could reorder output cleanup and
physical send termination. Windows Winsock
[shutdown documentation](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-shutdown)
states that receive shutdown can reset TCP when unread or subsequent
data arrives. No universal non-destructive receive-half shutdown
substitute. A dedicated SAEA path would require explicit exclusive
ownership before public exposure, preserved handshake suffix and
a redesigned close coordinator proving send/read physical join in
every failure path. Not justified as a drop-in optimization for rare
allocation extents. No implementation of that terminal-only design.

## Lower-risk mechanism to calibrate

Preserve cancellable NetworkStream.ReadAsync, and await each issued
receive in one compiler-generated async Task loop per connection.
Unlike V1's manual cached Action registration, the stock configured
ValueTask await is box-aware. In .NET 10.0.15
[ConfiguredValueTaskAwaitable](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/ConfiguredValueTaskAwaitable.cs)
uses the runtime state-machine-box callback;
[ThreadPoolWorkQueue](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/Threading/ThreadPoolWorkQueue.cs#L1723-L1752)
queues the existing box directly for that callback, rather than
allocating an ordinary callback wrapper. One task retained for the
whole connection could avoid both per-read pooled-box cache misses
and the manual subscription wrapper. Hypothesis, not RPC proof.

Standalone probe on Linux/Windows, no private API or unsafe accessor:
* Controlled ManualResetValueTaskSourceCore<int> source (same core
  used by .NET socket ValueTask) observes Pending in GetStatus,
  then completes before returning that observation to force the
  status/registration race. Compare cached manual Action and one
  stock async Task worker. 64 warmup pairs then 128 early and 128 late
  per mode. Measure only actual Core.OnCompleted synchronous
  allocation extent; require manual 0/32 B, worker 0/0 B, same
  callback and state identity and worker state exactly its returned
  lifetime Task, correct result and one consumption. This is a
  deterministic mechanism calibration, not forced crossing inside
  a real native socket.
* Actual loopback NetworkStream: 4096 pending-at-submit and 4096
  completed-before-submit receive results with one retained worker,
  256 warmup pairs. Coordinator issues exactly one pending physical
  read, submits its ValueTask, and consumes the result before
  another issue. No prefetch. Count read-start and command submission
  synchronous initiating-thread extents separately. A pending-at-submit
  receive may complete before worker registers; record actual statuses.
  Complete-before-submit is not a late registration. No inference of
  zero process-wide allocation or actual socket crossing frequency.
* 64 pending receive cancellation/recovery cases on the same socket.
  Verify original caller token and new payload after cancellation;
  join the worker after all requests. No socket closure to cancel.

The command handoff is an experimental Channel, not a production
implementation. It can incur allocations or scheduling costs of its
own; preserve all observed sizes. Success means only the controlled
mechanism and real socket correctness are supported. A later prototype
must account for handoff, worker retention, all completion/advance
extents, buffer ownership, execution context, fault and disposal
joins. Compare actual merged dev and V1 with original strict zero,
exact site and performance gates unchanged. Do not replace a 32 B
rare allocation with per-read handoff overhead or weaken cancellation.
