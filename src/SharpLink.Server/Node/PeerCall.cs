using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpLink;

internal sealed class SingleUseStream<T>(IAsyncEnumerable<T> source) : IAsyncEnumerable<T>
{
    private int _claimed;
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            throw new InvalidOperationException("An RPC stream can only be consumed once.");
        return source.GetAsyncEnumerator(cancellationToken);
    }
}

public sealed partial class PeerSession
{
    private long _buffered;

    // Keep the two-reference result slot for ordinary raw calls. Only a
    // negotiated success can carry a parsed business payload or local failure.
    private sealed class ParsedReply(PeerSession session, ReadOnlyMemory<byte> payload, SharpLinkMetadata? headers,
        SharpLinkException? failure = null) : SharpLinkNode.CompressedInput(session._node, session.CompressedSize(payload))
    {
        internal readonly ReadOnlyMemory<byte> Payload = payload;
        internal readonly SharpLinkMetadata? Headers = headers;
        internal readonly SharpLinkException? Failure = failure;
    }

    private readonly record struct ReceivedReply(object Body, PeerPayload? Owner) : IDisposable
    {
        internal ReadOnlyMemory<byte> Bytes => Owner == null ? (byte[])Body : Owner.Bytes;
        internal bool IsAdmissionRefusal => Body is byte[] && PeerFrame.IsAdmissionRefusal(Bytes.Span);
        internal SharpLinkNode.CompressedInput? Input => Body as ParsedReply;

        internal ReadOnlyMemory<byte> Read(SharpLinkInvocationObservation? observation, RpcFailureTrace? progress,
            bool trailers = false)
        {
            if (Body is byte[]) return PeerFrame.ReadResult(Bytes, out _, observation, trailers, progress);
            if (Body is not ParsedReply reply) throw (SharpLinkException)Body;
            if (trailers) observation?.RecordTrailers(reply.Headers);
            else
            {
                progress?.Reply(null, admission: false);
                observation?.RecordHeaders(reply.Headers);
            }
            if (reply.Failure != null) throw reply.Failure;
            return reply.Payload;
        }

        public void Dispose()
        {
            Input?.Dispose();
            Owner?.Dispose();
        }
    }

    private ReceivedReply RetainReply(ReceivedReply result)
    {
        if (_compression != null)
        {
            var bytes = result.Bytes;
            // Error results include admission markers, never compression
            // envelopes. Also leave the common headerless raw path inline.
            if (BinaryPrimitives.ReadInt32LittleEndian(bytes.Span) == 0 &&
                (BinaryPrimitives.ReadUInt16LittleEndian(bytes.Span[6..]) != 0 ||
                    bytes.Length > 8 && bytes.Span[8] != 0))
            {
                SharpLinkMetadata? headers;
                ReadOnlyMemory<byte> payload;
                try { payload = PeerFrame.ReadResult(bytes, out headers); }
                catch (SharpLinkException malformed) { return new(malformed, null); }
                try { result = new(new ParsedReply(this, payload, headers), result.Owner); }
                catch (SharpLinkException error)
                {
                    // The peer already executed this attempt. Publish a reply
                    // so the caller closes retry before observing local failure.
                    // Leave the original array or pool lease with the reader.
                    return new(new ParsedReply(this, default, headers, error), null);
                }
            }
        }
        result.Owner?.Retain();
        return result;
    }

    private sealed partial class PeerCall : WireCall, IRpcClientStreamSink, IRpcGeneratedServerBridge,
        ICallCancellationObserver, IOutputInterruption
    {
        private readonly RpcMethodDescriptor _method;
        private readonly CompressionSendPolicySnapshot? _policy;
        private readonly DeadlineCancellation _stop;

        // Only uploads need a callback receipt. A linked source could cancel
        // first and leave a later CancelAsync with an already-completed task.
        private sealed class UploadCancellation : CancellationTokenSource
        {
            internal Task? Callbacks;
            internal PeerChannel.TrackedInputs? Inputs;
        }

        private readonly UploadCancellation? _upload;
        internal CancellationToken UploadToken => _upload?.Token ?? Token;

        internal Task? StopUpload()
        {
            if (_upload == null) return null;
            Task callbacks;
            lock (_gate) callbacks = _upload.Callbacks ??= _upload.CancelAsync();
            // Stop wire production first. A later application registration
            // can block every earlier callback on that token indefinitely.
            // Signal hooks directly, outside the call lock. Clear only after
            // publication so a concurrent reader cannot return EOF too soon.
            if (Volatile.Read(ref _upload.Inputs) is { } inputs)
            {
                inputs.StopRemainingInputs();
                Volatile.Write(ref _upload.Inputs, null);
            }
            return callbacks;
        }

        // Allocate slot state only for active streams. Never await under _gate.
        private Dictionary<ushort, CreditWindow>? _credits;
        private Dictionary<ushort, Incoming>? _streams;
        private readonly Lock _gate = new();
        private int _endedInputs;

        internal IDisposable? ProducerLease;
        internal bool NeedsInputStop
        {
            get { lock (_gate) return _method.ClientStreamCount > _endedInputs; }
        }
        private bool _finished;
        private bool HasOutput => _method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        private readonly PeerWriter.RequestCompletion<ReceivedReply>? _result;
        internal PeerWriter.RequestCompletion<ReceivedReply> Result => _result ?? throw new InvalidOperationException();
        internal override DeadlineCancellation Cancellation => _stop;
        internal CancellationToken WaitToken => _stop.WaitToken;
        internal override IWriteCompletion Receipt => Result;
        internal override Task RequestFlush => Result.RequestFlush;
        internal override bool FlushedSuccessfully => Result.FlushedSuccessfully;
        internal override Exception? Failure => Result.Task.Exception?.InnerException;
        internal override void WriteFailed(Exception error)
        {
            // Unary and client-streaming calls wait directly on the response.
            // The first terminal, including a response before FlushAsync
            // returns, owns the result.
            if (!HasOutput && _method.Kind != RpcMethodKind.OneWay && Result.TrySetException(error))
                _ = Result.Task.Exception;
        }

        internal RpcMethodDescriptor Method => _method;
        internal override void AssignId(long id)
        {
            base.AssignId(id);
            // StreamAsync has already been pulled. Only the single pump
            // reaches this point, after checking cancellation and the route,
            // before publishing the call. The independent control frame can
            // be selected immediately after this request, never before it.
            if (_streams == null) return;
            lock (_gate)
            {
                if (Token.IsCancellationRequested) return;
                var output = _streams[0];
                if (!_session._receiveWindow.TryAcquireFirst(output)) return;
                try
                {
                    output.FirstCredit = _session._writer.Send(PeerFrame.Credit(_origin, id, 0, 1), Token);
                    output.Remaining = 1;
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                {
                    // Progress waiters or other controls may already own the
                    // reserve. Retry normally after the request flush.
                    _session._receiveWindow.Release(output);
                }
            }
        }

        internal void PrepareOutput(int width)
        {
            lock (_gate) GetStream(0).Width = width;
        }

        internal Task? FirstCredit => HasOutput ? _streams?[0].FirstCredit : null;

        internal PeerCall(PeerSession session, byte origin, long id, RpcMethodDescriptor method,
            TimeSpan remaining, CancellationToken token, CompressionSendPolicySnapshot? policy,
            PeerChannel.TrackedInputs? inputs = null)
            : base(session, origin, id)
        {
            _policy = policy;
            _method = method;
            if (_outgoing)
            {
                _result = new();
                // The cancellation observer can run during construction.
                if (method.HasClientStreams) _upload = new() { Inputs = inputs };
            }
            _stop = new(remaining, session._node.Clock, token, session._closed.Token,
                separateWait: _outgoing && method.HasClientStreams,
                observer: this);
            Token = _stop.Token;
        }

        void ICallCancellationObserver.OnCancellation(DeadlineCancellation reason)
        {
            if (_outgoing)
            {
                // Withdraw unsubmitted items before publishing a local Cancel.
                _ = StopUpload();
                if (!Result.Task.IsCompleted)
                {
                    // Publish withdrawal before releasing the caller. Prepare
                    // can be suspended in eligibility or a clock callback.
                    WithdrawIfQueued();
                    CancelResult(reason);
                }
                // The request may still be flushing. Until ReadStream takes
                // ownership there is no reader cancellation registration.
                if (HasOutput)
                    lock (_gate)
                        if (_streams?[0] is { Claimed: false } output) Abandon(output);
                return;
            }
            if (reason.TimedOut)
                lock (_gate) ExpireInbound();
            else if (!Volatile.Read(ref _finished))
                lock (_gate) CancelInboundTrace();
        }

        internal void FailUpload(Exception error)
        {
            // A terminal response owns the remaining output and its trailers.
            // A producer that exits late must not cancel that output.
            if (UploadToken.IsCancellationRequested) return;
            if (_trace?.Failure is { } progress)
            {
                // More than one named input can fail. Publish its identity
                // before waking the waiter, without waiting for other inputs.
                lock (_gate)
                {
                    if (Result.Task.IsCompleted) return;
                    progress.UploadFailed(error);
                    if (!Result.TrySetException(error)) return;
                }
            }
            else if (!Result.TrySetException(error)) return;
            _ = Result.Task.Exception;
            CloseReaders(error);
            Cancel();
        }

        internal override void Fail(Exception error)
        {
            // A producer or transport failure can win before the response await is
            // reached. Observe the fault here too, without consuming it for awaiters.
            if (_outgoing && Result.TrySetException(error)) _ = Result.Task.Exception;
            CloseReaders(error);
            Cancel();
            // The consumer can be paused after yielding an item. Session
            // completion cannot depend on its next MoveNext or disposal.
            if (_outgoing) ReleaseReaders();
        }

        Exception? IOutputInterruption.Interrupt(CancellationToken token)
        {
            // The budget token's physical cancellation callbacks may still be
            // queued. Claim cancellation before a later disconnect can win.
            if (!Result.Task.IsCompleted)
            {
                WithdrawIfQueued();
                Result.TrySetCanceled(token);
            }
            return Failure;
        }

        private void CancelResult(DeadlineCancellation reason)
        {
            bool faulted = false;
            if (reason.TimedOut) faulted = Result.TrySetException(Deadline());
            else if (reason.CallerCancellation is { IsCancellationRequested: true } caller)
                Result.TrySetCanceled(caller);
            else if (_session._closed.IsCancellationRequested) faulted = Result.TrySetException(Disconnected());
            else
            {
                // Complete may race Finish after checking the result. Keep the
                // private token for Classify without reopening a disposed source.
                // Only an observer firing during construction can lack the cache.
                var token = Token;
                if (!token.CanBeCanceled) token = reason.Token;
                faulted = Result.TrySetException(new TaskCanceledException(null, null, token));
            }
            // Cancellation can race admission, even before the writer is
            // obtained and the reply can be awaited.
            if (faulted) _ = Result.Task.Exception;
        }

        // Outgoing calls never own an incoming trace. Use this slot to
        // distinguish upload errors from rejections before the first credit.
        internal void ObserveOutbound(NodeTelemetry.Scope scope) => _trace = scope;

        internal override void Complete(ReceivedReply result)
        {
            // A pre-dispatch rejection can arrive before the first upload credit.
            if (_method.Kind == RpcMethodKind.OneWay)
            {
                try { PeerFrame.ReadResult(result.Bytes, out _, progress: _trace?.Failure, rejectionOnly: true); }
                catch (Exception error) { Fail(error); return; }
                throw PeerFrame.Protocol();
            }
            if (Token.IsCancellationRequested && !Result.Task.IsCompleted) CancelResult(_stop);
            if (Result.Task.IsCompleted) return;
            result = _session.RetainReply(result);
            if (!Result.TrySetResult(result))
            {
                result.Dispose();
                return;
            }
            _ = StopUpload();
            CloseReaders(null);
        }

        internal void ValidateOutputEnd()
        {
            lock (_gate)
                if (_streams == null || !_streams.TryGetValue(0, out var output) || !output.Ended)
                    throw PeerFrame.Protocol();
        }

        private void CloseReaders(Exception? error)
        {
            lock (_gate)
            {
                // A disconnect can close the readers before the session's
                // asynchronous cancellation reaches this call. Settle the
                // inbound trace before _finished suppresses that notification.
                if (error != null && !_outgoing && !TimedOut) CancelInboundTrace();
                _finished = true;
                if (_streams != null)
                    foreach (var (_, stream) in _streams)
                    {
                        if (!stream.Ended) stream.Failure ??= error;
                        stream.Wake();
                        _session._receiveWindow.Withdraw(stream);
                    }
            }
        }

        private Incoming GetStream(ushort id)
        {
            _streams ??= [];
            if (!_streams.TryGetValue(id, out var stream))
                _streams.Add(id, stream = new(this));
            return stream;
        }

        private CreditWindow Credit(ushort id)
        {
            lock (_gate)
            {
                _credits ??= [];
                if (!_credits.TryGetValue(id, out var signal))
                    _credits.Add(id, signal = new(this));
                return signal;
            }
        }

        internal override void Receive(PeerFrame frame)
        {
            if (frame.Body.Length < 2) throw PeerFrame.Protocol();
            var stream = BinaryPrimitives.ReadUInt16LittleEndian(frame.Body);
            if (stream == 0 && !HasOutput || stream > _method.ClientStreamCount ||
                (stream == 0) == _outgoing == (frame.Kind == PeerOp.Credit))
                throw PeerFrame.Protocol();
            if (frame.Kind == PeerOp.Credit)
            {
                int count = frame.CreditCount;
                if (count != 1 && _session._compression != null) throw PeerFrame.Protocol();
                Credit(stream).Grant(count);
                return;
            }
            lock (_gate)
            {
                if (_finished || Token.IsCancellationRequested) return;
                var input = GetStream(stream);
                if (input.Ended) throw PeerFrame.Protocol();
                if (frame.Kind == PeerOp.End)
                {
                    if (stream != 0) ++_endedInputs;
                    input.Ended = true;
                    input.Wake();
                    _session._receiveWindow.Withdraw(input);
                    return;
                }
                if (input.Remaining == 0 || input.Width != 0 && frame.Body.Length != input.Width)
                    throw PeerFrame.Protocol();
                --input.Remaining;
                // Already authorized items can arrive after a named input was
                // dropped. Never retain them or grant more credit for that slot.
                if (input.Abandoned) return;
                if (_session._compression != null)
                {
                    // Compression always uses a single-item credit. Its input
                    // can arrive before the credit's own flush has completed.
                    try { input.Compressed = _session.RetainInput(frame.Body.AsMemory(2)); }
                    catch (SharpLinkException error)
                    {
                        input.Failure = error;
                        Abandon(input);
                        return;
                    }
                }
                input.Items[input.Received++] = frame.Body;
                input.Wake();
            }
        }

        private void Abandon(Incoming input)
        {
            lock (_gate)
            {
                input.Abandoned = true;
                input.Compressed?.Dispose();
                input.Compressed = null;
                input.Items = default;
                input.Wake();
                // A decoder may still own the item it removed from its slot.
                if (!input.Decoding) _session._receiveWindow.Release(input);
            }
        }

        // Failing just the new read would still strand a handler awaiting
        // Task.WhenAll while another producer waits for this stream's turn.
        // Only an impossible grant ends sibling reads. Disposing or cancelling
        // a single reader still abandons just that input.
        private void RefuseDependentReads()
        {
            foreach (var (_, stream) in _streams!)
            {
                if (!stream.Claimed || stream.Abandoned || stream.Ended) continue;
                stream.Refused = true;
                Abandon(stream);
            }
        }

        private void ReleaseReaders()
        {
            lock (_gate)
                if (_streams != null)
                    foreach (var (_, input) in _streams) Abandon(input);
        }

        internal override void Finish()
        {
            CloseReaders(null);
            Cancel();
            ReleaseReaders();
            if (_upload != null)
            {
                // OpenCall can fail before a producer exists, racing an
                // observer that has claimed cancellation but not signalled it.
                _ = StopUpload();
                _upload.Dispose();
            }
            _stop.Dispose();
            ProducerLease?.Dispose();
        }

        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
        {
            Token.ThrowIfCancellationRequested();
            _trace?.Failure?.Stage(RpcFailureStage.Execute, "application");
        }
    }

    private void AcceptCall(PeerFrame frame)
    {
        bool reserved = false;
        (long Contract, long Generation, RpcMethodDescriptor Method) target = default;
        SharpLinkNode.CompressedInput? compressed = null;
        ReadOnlyMemory<byte> body = frame.Tail == null ? frame.Body : frame.Tail.Bytes;
        try
        {
            var customClock = !ReferenceEquals(_node.Clock, TimeProvider.System);
            if (_state != PeerSessionState.Active || _closed.IsCancellationRequested ||
                !customClock && Authentication?.IsExpiredOn(_node.Clock) == true) throw Unavailable();
            if (body.Length is > 8 and < PeerRequest.Prefix) throw PeerFrame.Protocol();
            var route = BinaryPrimitives.ReadUInt64LittleEndian(body.Span);
            var remaining = body.Length == 8 ? _node.Limits.CallTimeout :
                TimeSpan.FromTicks(BinaryPrimitives.ReadInt64LittleEndian(body.Span[8..]));
            if (remaining <= TimeSpan.Zero) throw Deadline();
            if (remaining > _node.Limits.CallTimeout) remaining = _node.Limits.CallTimeout;
            var offset = body.Length == 8 ? 8 : PeerRequest.Prefix;
            var countAndFlags = offset == 8 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(body.Span[16..]);
            var probe = (countAndFlags & PeerRequest.ProbeFlag) != 0;
            var count = countAndFlags & ~PeerRequest.ProbeFlag;
            SharpLinkMetadata? metadata = null;
            if (count != 0)
            {
                using var reader = PeerFrame.Decode(body);
                reader.BaseStream.Position = offset;
                metadata = PeerFrame.ReadMetadata(reader, count);
                offset = checked((int)reader.BaseStream.Position);
            }
            var args = body[offset..];
            lock (_bindings)
                if (!Routes.TryGetValue(route, out target))
                    throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The route was retired.");
            EnsureBusinessAllowed(target.Contract);
            reserved = true;
            if (Interlocked.Add(ref _buffered, body.Length) > _node.Limits.ReceiveBytes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Request buffer capacity exhausted.");
            compressed = RetainInput(args);
            // Register before the reader can encounter Cancel, Credit or End,
            // and before GoAway can publish the boundary. A custom clock can
            // reenter drain even from the first timestamp or timer creation.
            var deadline = customClock ? default : RpcDeadline.Create(remaining, _node.Clock);
            var call = new PeerCall(this, Remote, frame.Id, target.Method,
                customClock ? Timeout.InfiniteTimeSpan : remaining, default, CapturePolicy(true));
            var dispatch = _inbound!.Register(this, call);
            var timing = NodeTelemetry.StartAdmission();
            ValueTask<RpcServiceCall<object>> pending = default;
            if (customClock) dispatch.DeferAdmission(target.Contract, target.Generation, probe, remaining);
            else pending = _node.AcquireAsync<object>(null, EndpointName, Authentication, SessionId, target.Contract,
                target.Method.MethodId, target.Generation, call.Token, call.Cancellation, timing, dispatch.Lease, probe);
            frame.Tail?.Retain();
            dispatch.Queue(call, new(pending, args, body.Length, deadline, metadata, timing, frame.Tail, compressed));
        }
        catch (Exception error)
        {
            compressed?.Dispose();
            if (reserved) Interlocked.Add(ref _buffered, -body.Length);
            _ = RejectBeforeDispatchAsync(frame.Id, error, method: reserved ? target.Method : null);
        }
    }

    // Run on the existing dispatch worker. The session has already accepted
    // this ID, so a concurrent GoAway must still allow its terminal to flush.
    private ValueTask StartInboundAdmission(PeerCall call, InboundInvocation request, InboundDispatch dispatch,
        (long Contract, long Generation, bool Probe, TimeSpan Budget) target)
    {
        RpcDeadline deadline;
        try
        {
            // The wire carries a duration. Start the receiver's single budget
            // at the first safe node-clock sample, before checking credentials.
            var clock = _node.Clock;
            call.Token.ThrowIfCancellationRequested();
            var origin = clock.GetTimestamp();
            call.Token.ThrowIfCancellationRequested();
            deadline = RpcDeadline.Create(target.Budget, origin, clock.TimestampFrequency);
            call.Token.ThrowIfCancellationRequested();
            if (Authentication?.IsExpiredOn(clock) == true) throw Unavailable();
            call.Cancellation.ArmInbound(deadline, clock);
        }
        catch (Exception error)
        {
            if (!call.Token.IsCancellationRequested)
            {
                request.Compressed?.Dispose();
                return new(RejectBeforeDispatchAsync(call.Id, error, request.Input, request.Bytes, call.Method));
            }
            // A Cancel, disconnect or inline timer tick already won. Preserve
            // the normal cancelled admission path, including OneWay semantics.
            deadline = default;
        }
        var pending = _node.AcquireAsync<object>(null, EndpointName, Authentication, SessionId, target.Contract,
            call.Method.MethodId, target.Generation, call.Token, call.Cancellation, request.Timing, dispatch.Lease, target.Probe);
        return ExecuteInboundAsync(call, request with { Pending = pending, Deadline = deadline }, dispatch);
    }

    private async Task ReportRejectionAsync(RpcMethodDescriptor method, Exception error, RpcFailureStage stage)
    {
        // A listener can block or reenter the node. Publish on a worker, never
        // under the reader's send lock, without delaying the rejection frame.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var trace = NodeTelemetry.Begin(true, method, TransportRole, started: started);
        trace?.Failure?.Stage(stage);
        trace?.Complete(error);
    }

    private async Task RejectBeforeDispatchAsync(long id, Exception error, PeerPayload? input = null, int bytes = 0,
        RpcMethodDescriptor? method = null)
    {
        // The reader registers the rejection under _send. A deferred clock
        // failure already holds the call itself until this flush completes.
        using var pending = bytes == 0 ? BeginControl() : default;
        var report = method is { } target && NodeTelemetry.CallsEnabled
            ? ReportRejectionAsync(target, error, bytes == 0 ? RpcFailureStage.Decode : RpcFailureStage.Admission)
            : null;
        try
        {
            if (bytes != 0) Interlocked.Add(ref _buffered, -bytes);
            input?.Dispose();
            await _writer.SendError(Remote, id, error).ConfigureAwait(false);
        }
        catch (Exception) { Abort(); }
        if (report != null) await report.ConfigureAwait(false);
    }

    private readonly record struct InboundInvocation(ValueTask<RpcServiceCall<object>> Pending,
        ReadOnlyMemory<byte> Arguments, int Bytes, RpcDeadline Deadline, SharpLinkMetadata? Metadata,
        NodeTelemetry.AdmissionTiming? Timing, PeerPayload? Input, SharpLinkNode.CompressedInput? Compressed);

    // A directly receipted response can finish the invocation synchronously.
    // The dispatch keeps the call registered until both owners are done.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ExecuteInboundAsync(PeerCall call, InboundInvocation request, InboundDispatch dispatch)
    {
        var pool = _node.RuntimeContext.Buffers;
        var trace = NodeTelemetry.Begin(true, call.Method, TransportRole, started: request.Timing?.Started ?? 0);
        RpcServiceCall<object>? lease = null;
        Task? flush = null;
        try
        {
            Exception? failure = null;
            try { lease = await request.Pending.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            call.BeginInbound(trace, lease);
            if (lease != null) NodeTelemetry.Lease(1);
            request.Timing?.Publish();
            if (lease == null || call.Token.IsCancellationRequested)
            {
                flush = call.Reply(dispatch, request.Deadline, failure, admission: lease == null);
                return;
            }
            var buffer = pool.Rent(_maxPayload);
            PeerPayload? owner = null;
            try
            {
                try
                {
                    call.Token.ThrowIfCancellationRequested();
                    // The eight-byte form has no business envelope, even when
                    // compression was selected. Longer requests must still carry
                    // the negotiated discriminator for an empty argument list.
                    trace?.Failure?.Stage(RpcFailureStage.Decode);
                    using var decoded = request.Bytes == sizeof(ulong) ? new DecodedPayload(default) :
                        DecodeBusiness(request.Arguments, call.Token, request.Compressed);
                    trace?.Failure?.Stage(RpcFailureStage.Execute, "application");
                    await lease.ActivateAsync(SessionId).ConfigureAwait(false);
                    // The generated stub still has to validate the argument
                    // vector before calling EnsureUserCodeEntry.
                    trace?.Failure?.Stage(RpcFailureStage.Decode);
                    var entry = call.CreateEntry(request.Deadline, request.Metadata, lease.Method);
                    await lease.ExecuteAsync(call, call.Id, new(decoded.Bytes), buffer, call.Token, entry)
                        .ConfigureAwait(false);
                }
                catch (Exception error) { failure = error; }
                if (failure == null && call.Method.Kind != RpcMethodKind.OneWay &&
                    _compression == null && PeerPayload.ShouldRetain(buffer))
                    owner = new(pool, buffer);
                flush = call.Reply(dispatch, request.Deadline, failure, body: failure == null && owner == null ? buffer.WrittenMemory : default,
                    owner: owner);
            }
            finally
            {
                if (owner == null) pool.Return(buffer);
                else owner.Dispose();
            }
        }
        catch (Exception error)
        {
            flush ??= call.FailInbound(error);
            Abort();
        }
        finally
        {
            // Cancellation may precede the physical handler's return. The
            // request belongs to that handler until the invocation exits.
            // Admission rejection and cancellation can bypass the decoder.
            request.Compressed?.Dispose();
            request.Input?.Dispose();
            Interlocked.Add(ref _buffered, -request.Bytes);
            try
            {
                if (lease != null)
                {
                    // Reply has selected the terminal. Publish the final token
                    // signal while the service is still alive. Finish can run
                    // much later, after the writer releases its response hold.
                    call.Cancel();
                    if (call.Cancellation.HasPendingCallbacks)
                    {
                        if (lease.DeferRelease(call.Cancellation)) dispatch.DetachLease(lease);
                    }
                    else await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Service release failed: {0}", ex); }
            if (trace?.CancellationReport is { } report) await report.ConfigureAwait(false);
            if (flush != null) await flush.ConfigureAwait(false);
        }
    }

    internal static SharpLinkException Deadline() => new(SharpLinkErrorCode.DeadlineExceeded, "The RPC deadline elapsed.");
}
