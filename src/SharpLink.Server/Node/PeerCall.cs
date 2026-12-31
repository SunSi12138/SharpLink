using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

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
    private readonly SemaphoreSlim _receiveSlots;
    /// <summary>Gets the worst-case incoming stream bytes with outstanding receive reservations.</summary>
    public int ReservedStreamBytes => (_node.Limits.ReceiveBytes / _maxPayload - _receiveSlots.CurrentCount) * _maxPayload;

    private sealed class PeerCall : IRpcClientStreamSink, IRpcGeneratedServerBridge, IResponseMetadataWriter, IRequestSubmission
    {
        private readonly PeerSession _session;
        private readonly byte _origin;
        private readonly long _id;
        private readonly RpcMethodDescriptor _method;
        private readonly CompressionSendPolicySnapshot? _policy;
        private readonly CancellationTokenSource _stop;
        private readonly CancellationTokenSource _timeout;
        // Allocate slot state only for active streams. Never await under _gate.
        private Dictionary<ushort, SemaphoreSlim>? _credits;
        private Dictionary<ushort, Channel<byte[]>>? _streams;
        private readonly Lock _gate = new();
        private HashSet<ushort>? _grants;
        private HashSet<ushort>? _abandonedGrants, _endedInputs;
        internal IDisposable? ProducerLease;
        internal bool NeedsInputStop
        {
            get { lock (_gate) return _method.ClientStreamCount > (_endedInputs?.Count ?? 0); }
        }
        private HashSet<ushort>? _readers;
        private bool _finished;
        private CancellationTokenSource? _outputSlotWaiter;
        private SharpLinkMetadata? _headers, _trailers;
        private bool _outgoing => _origin == _session._origin;
        private bool HasOutput => _method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        private readonly TaskCompletionSource<byte[]>? _result;
        internal TaskCompletionSource<byte[]> Result => _result ?? throw new InvalidOperationException();
        private TaskCompletionSource? _cleanup;
        private bool _released;
        internal Task Finished
        {
            get
            {
                lock (_gate) return _released ? Task.CompletedTask :
                    (_cleanup ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }
        internal CancellationToken Token { get; }
        internal CancellationTokenSource Cancellation => _stop;
        private int _submission; // 0 queued, 1 submitted, 2 withdrawn by disconnect
        bool IRequestSubmission.TrySubmit() => Interlocked.CompareExchange(ref _submission, 1, 0) == 0;
        internal RpcDeliveryException Disconnected(Exception? cause = null)
            => new(Interlocked.CompareExchange(ref _submission, 2, 0) == 1, cause);
        internal bool TimedOut => _timeout.IsCancellationRequested;
        internal long Id => _id;

        internal PeerCall(PeerSession session, byte origin, long id, RpcMethodDescriptor method,
            TimeSpan remaining, CancellationToken token, CompressionSendPolicySnapshot? policy)
        {
            _policy = policy;
            (_session, _origin, _id, _method) = (session, origin, id, method);
            _timeout = new(remaining, session._node.Clock);
            _stop = token.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(token, _timeout.Token, session._closed.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token, session._closed.Token);
            Token = _stop.Token;
            if (_outgoing) _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Write(long generation, bool trailers, SharpLinkMetadata metadata)
        {
            lock (_gate)
            {
                if (_finished || generation != _id || trailers != HasOutput ||
                    (trailers ? _trailers : _headers) != null)
                    throw new InvalidOperationException("Response metadata is no longer writable.");
                if (trailers) _trailers = metadata;
                else _headers = metadata;
            }
        }

        internal byte[] Response(Exception? failure, ReadOnlyMemory<byte> body)
        {
            if (failure == null) body = _session.EncodeBusiness(body, true, _policy, Token);
            lock (_gate)
            {
                _finished = true;
                return PeerFrame.Result(failure, body, HasOutput ? _trailers : _headers);
            }
        }

        internal void Cancel()
        {
            try { _ = _stop.CancelAsync(); } catch (ObjectDisposedException) { }
        }

        internal void Fail(Exception error)
        {
            // A producer or transport failure can win before AwaitResultAsync is
            // reached. Observe the fault here too, without consuming it for awaiters.
            if (_outgoing && Result.TrySetException(error)) _ = Result.Task.Exception;
            CloseReaders(error);
            Cancel();
        }

        internal async Task<byte[]> AwaitResultAsync()
        {
            using var cancellation = Token.UnsafeRegister(static state =>
            {
                var call = (PeerCall)state!;
                if (call.TimedOut) call.Result.TrySetException(Deadline());
                else if (call._session._closed.IsCancellationRequested) call.Result.TrySetException(call.Disconnected());
                else call.Result.TrySetCanceled(call.Token);
            }, this);
            return await Result.Task.ConfigureAwait(false);
        }

        internal void Complete(byte[] result)
        {
            // A pre-dispatch rejection can arrive before the first upload credit.
            if (_method.Kind == RpcMethodKind.OneWay)
            {
                try { PeerFrame.ReadResult(result, out _); }
                catch (Exception error) { Fail(error); return; }
                throw PeerFrame.Protocol();
            }
            if (Result.TrySetResult(result)) CloseReaders(null);
        }

        private void CloseReaders(Exception? error)
        {
            lock (_gate)
            {
                _finished = true;
                if (_streams != null)
                    foreach (var stream in _streams.Values) stream.Writer.TryComplete(error);
                // A response can reject a stream without ever granting an item.
                // This private token belongs only to SemaphoreSlim.WaitAsync.
                _outputSlotWaiter?.Cancel();
            }
        }

        private Channel<byte[]> GetStream(ushort id)
        {
            lock (_gate)
            {
                _streams ??= [];
                if (!_streams.TryGetValue(id, out var stream))
                    _streams.Add(id, stream = Channel.CreateBounded<byte[]>(1));
                if (_finished) stream.Writer.TryComplete();
                return stream;
            }
        }

        private SemaphoreSlim Credit(ushort id)
        {
            lock (_gate)
            {
                _credits ??= [];
                if (!_credits.TryGetValue(id, out var signal))
                    _credits.Add(id, signal = new(0, 1));
                return signal;
            }
        }

        internal void Receive(PeerFrame frame)
        {
            if (frame.Body.Length < 2) throw PeerFrame.Protocol();
            var stream = BinaryPrimitives.ReadUInt16LittleEndian(frame.Body);
            if (stream == 0 && !HasOutput || stream > _method.ClientStreamCount ||
                (stream == 0) == _outgoing == (frame.Kind == PeerOp.Credit))
                throw PeerFrame.Protocol();
            if (frame.Kind == PeerOp.Credit)
            {
                Credit(stream).Release();
                return;
            }
            var input = GetStream(stream);
            if (frame.Kind == PeerOp.End)
            {
                lock (_gate)
                {
                    if (stream != 0) (_endedInputs ??= []).Add(stream);
                    _abandonedGrants?.Remove(stream);
                    input.Writer.TryComplete();
                }
                return;
            }
            lock (_gate)
            {
                if (_finished || Token.IsCancellationRequested) return;
                // The one item already authorized on a cancelled input may still
                // cross another slot's messages. Discard it without retaining bytes.
                if (_abandonedGrants?.Remove(stream) == true) return;
                if (_grants?.Remove(stream) != true || !input.Writer.TryWrite(frame.Body)) throw PeerFrame.Protocol();
            }
        }

        internal void Finish()
        {
            CloseReaders(null);
            Cancel();
            lock (_gate)
                if (_streams != null)
                    foreach (var input in _streams.Values)
                        while (input.Reader.TryRead(out _)) { }
            _stop.Dispose();
            _timeout.Dispose();
            ProducerLease?.Dispose();
            lock (_gate)
            {
                _released = true;
                _cleanup?.TrySetResult();
            }
        }

        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
            => Token.ThrowIfCancellationRequested();

        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
            => new SingleUseStream<T>(ReadStream(streamId, codec, payloadNullable, cancellationToken));

        internal async IAsyncEnumerable<T> ReadStream<T>(ushort id, IRpcCodec<T> codec, bool nullable,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            lock (_gate)
                if (!(_readers ??= []).Add(id)) throw new InvalidOperationException("A stream slot already has a reader.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Token, cancellationToken);
            var input = GetStream(id).Reader;
            var grant = new PeerFrame(PeerOp.Credit, _origin, _id, PeerFrame.Encode(w => w.Write(id)));
            while (!input.Completion.IsCompleted)
            {
                // Each grant reserves a full negotiated frame, shared across
                // streams. Never stall the session reader on a slow consumer.
                if (!_session._receiveSlots.Wait(0))
                {
                    if (id != 0) await _session._receiveSlots.WaitAsync(linked.Token).ConfigureAwait(false);
                    else
                    {
                        using var slot = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                        lock (_gate)
                        {
                            if (_finished) break;
                            _outputSlotWaiter = slot;
                        }
                        try { await _session._receiveSlots.WaitAsync(slot.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!linked.IsCancellationRequested) { break; }
                        finally { lock (_gate) _outputSlotWaiter = null; }
                    }
                }
                T? value;
                try
                {
                    lock (_gate)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (_finished) break;
                        if (!(_grants ??= []).Add(id)) throw PeerFrame.Protocol();
                    }
                    await _session._writer.Send(grant, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
                    if (!await input.WaitToReadAsync(linked.Token).ConfigureAwait(false)) break;
                    if (!input.TryRead(out var item)) throw PeerFrame.Protocol();
                    using var decoded = _session.DecodeBusiness(item.AsMemory(2), linked.Token);
                    value = codec.Deserialize(new ReadOnlySequence<byte>(decoded.Bytes));
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_grants?.Remove(id) == true && linked.IsCancellationRequested && !_finished && !input.Completion.IsCompleted)
                            (_abandonedGrants ??= []).Add(id);
                        if (linked.IsCancellationRequested) input.TryRead(out _);
                    }
                    _session._receiveSlots.Release();
                }
                if (!nullable && value is null) throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null stream item.");
                yield return value!;
            }
            await input.Completion.ConfigureAwait(false);
        }

        public Task SendClientStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, CancellationToken cancellationToken = default)
        {
            return SendInputAsync();
            async Task SendInputAsync()
            {
                try { await ProduceAsync(streamId, stream, codec, cancellationToken).ConfigureAwait(false); }
                catch (Exception error)
                {
                    if (!Token.IsCancellationRequested) Fail(error);
                    throw;
                }
            }
        }

        public ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
            SharpLinkCallContextSnapshot? callContext = null)
            => new(ProduceAsync(streamId, stream, codec, cancellationToken));

        private async Task ProduceAsync<T>(ushort id, IAsyncEnumerable<T> stream, IRpcCodec<T> codec, CancellationToken token)
        {
            await using var source = stream.GetAsyncEnumerator(token);
            try
            {
                var credits = Credit(id);
                while (true)
                {
                    // Reserve before MoveNext so a paused consumer also pauses user production.
                    await credits.WaitAsync(token).ConfigureAwait(false);
                    if (!await source.MoveNextAsync().ConfigureAwait(false)) break;
                    token.ThrowIfCancellationRequested();
                    var pool = _session._node.RuntimeContext.Buffers;
                    var writer = pool.Rent(_session._maxPayload);
                    try
                    {
                        codec.Serialize(source.Current, writer);
                        var encoded = _session.EncodeBusiness(writer.WrittenMemory, !_outgoing, _policy, token);
                        var body = new byte[encoded.Length + 2];
                        BinaryPrimitives.WriteUInt16LittleEndian(body, id);
                        encoded.CopyTo(body.AsMemory(2));
                        await _session._writer.Send(new(PeerOp.Item, _origin, _id, body)).ConfigureAwait(false);
                    }
                    finally { pool.Return(writer); }
                }
            }
            catch (Exception error)
            {
                // A generated writer awaits all named inputs. Signal the first
                // fault before disposal, independently of other producers.
                if (_outgoing && !Token.IsCancellationRequested) Fail(error);
                throw;
            }
            await _session._writer.Send(new(PeerOp.End, _origin, _id, PeerFrame.Encode(w => w.Write(id)))).ConfigureAwait(false);
        }
    }

    private void AcceptCall(PeerFrame frame)
    {
        bool reserved = false;
        try
        {
            if (!IsActive) throw Unavailable();
            if (frame.Body.Length is > 8 and < 18) throw PeerFrame.Protocol();
            var route = BinaryPrimitives.ReadUInt64LittleEndian(frame.Body);
            var remaining = frame.Body.Length == 8 ? _node.Limits.CallTimeout :
                TimeSpan.FromTicks(BinaryPrimitives.ReadInt64LittleEndian(frame.Body.AsSpan(8)));
            if (remaining <= TimeSpan.Zero) throw Deadline();
            if (remaining > _node.Limits.CallTimeout) remaining = _node.Limits.CallTimeout;
            var offset = frame.Body.Length == 8 ? 8 : 18;
            SharpLinkMetadata? metadata = null;
            if (offset == 18 && BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(16)) != 0)
            {
                using var reader = PeerFrame.Decode(frame.Body);
                reader.BaseStream.Position = 16;
                metadata = PeerFrame.ReadMetadata(reader);
                offset = checked((int)reader.BaseStream.Position);
            }
            var args = new ReadOnlySequence<byte>(frame.Body.AsMemory(offset));
            (long Contract, long Generation, RpcMethodDescriptor Method) target;
            lock (_bindings)
                if (!Routes.TryGetValue(route, out target))
                    throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The route was retired.");
            EnsureBusinessAllowed(target.Contract);
            reserved = true;
            if (Interlocked.Add(ref _buffered, frame.Body.Length) > _node.Limits.ReceiveBytes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Request buffer capacity exhausted.");
            var call = new PeerCall(this, Remote, frame.Id, target.Method, remaining, default, CapturePolicy(true));
            if (!_inbound!.Calls.TryAdd(frame.Id, call)) throw PeerFrame.Protocol();
            var context = new SharpLinkCallContextSnapshot(SessionId, Authentication,
                RpcDeadline.Create(remaining, _node.Clock), _node.Clock, metadata);
            var pending = _node.AcquireAsync<object>(null, EndpointName, Authentication, SessionId, target.Contract,
                target.Method.MethodId, target.Generation, call.Token, call.Cancellation);
            _ = DispatchAsync(call, pending, target.Method, args, frame.Body.Length, context);
        }
        catch (Exception error)
        {
            if (reserved) Interlocked.Add(ref _buffered, -frame.Body.Length);
            ControlSend(new(PeerOp.Response, Remote, frame.Id, PeerFrame.Result(error)));
        }
    }

    private async Task DispatchAsync(PeerCall call, ValueTask<RpcServiceCall<object>> pending, RpcMethodDescriptor method,
        ReadOnlySequence<byte> args, int bytes, SharpLinkCallContextSnapshot context)
    {
        // Leave the session reader before any activation, codec or user work.
        await Task.Yield();
        var pool = _node.RuntimeContext.Buffers;
        var trace = NodeTelemetry.Begin(true, method, TransportRole);
        Exception? terminal = null;
        RpcServiceCall<object>? lease = null;
        Task? flush = null;
        try
        {
            try { lease = await pending.ConfigureAwait(false); }
            catch (Exception error)
            {
                terminal = error;
                if (method.Kind != RpcMethodKind.OneWay)
                    ControlSend(new(PeerOp.Response, Remote, call.Id, PeerFrame.Result(call.TimedOut ? Deadline() : error)));
                else if (call.NeedsInputStop) ControlSend(new(PeerOp.Cancel, Remote, call.Id, []));
                return;
            }
            NodeTelemetry.Lease(1);
            var buffer = pool.Rent(_maxPayload);
            try
            {
                Exception? failure = null;
                try
                {
                    call.Token.ThrowIfCancellationRequested();
                    using var decoded = DecodeBusiness(args.First, call.Token);
                    args = new ReadOnlySequence<byte>(decoded.Bytes);
                    await lease.ActivateAsync(SessionId).ConfigureAwait(false);
                    var deadline = new RpcGeneratedEntryDeadline(context, default).WithResponseWriter(call, call.Id);
                    await lease.ExecuteAsync(call, call.Id, args, buffer, call.Token, deadline)
                        .ConfigureAwait(false);
                }
                catch (Exception error) { failure = call.TimedOut ? Deadline() : error; }
                terminal = failure;
                if (method.Kind == RpcMethodKind.OneWay)
                {
                    if (call.NeedsInputStop) ControlSend(new(PeerOp.Cancel, Remote, call.Id, []));
                }
                else
                {
                    byte[] response;
                    try { response = call.Response(failure, failure == null ? buffer.WrittenMemory : default); }
                    catch (Exception error) { terminal = error; response = PeerFrame.Result(error); }
                    if (response.Length > _maxPayload)
                    {
                        terminal = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Response exceeds frame capacity.");
                        response = PeerFrame.Result(terminal);
                    }
                    if (!_closed.IsCancellationRequested)
                        lease.CompleteHealth(terminal, call.Token, call.TimedOut);
                    try { flush = _writer.Send(new(PeerOp.Response, Remote, call.Id, response)); }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                    {
                        terminal = error;
                        flush = _writer.Send(new(PeerOp.Response, Remote, call.Id, PeerFrame.Result(error)));
                    }
                }
            }
            finally { pool.Return(buffer); }
        }
        catch (Exception error) { terminal = error; Abort(); }
        finally
        {
            Interlocked.Add(ref _buffered, -bytes);
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Service release failed: {0}", ex); }
            if (lease != null) NodeTelemetry.Lease(-1);
            // The writer owns an independent response copy. Keep the physical
            // call registered until flush, but never charge a completed service
            // and a released scope for time waiting on the transport.
            if (flush != null)
            {
                try { await flush.ConfigureAwait(false); }
                catch (Exception error) { terminal = error; Abort(); }
            }
            trace?.Complete(terminal);
            _inbound!.Calls.TryRemove(call.Id, out _);
            call.Finish();
        }
    }

    internal static SharpLinkException Deadline() => new(SharpLinkErrorCode.DeadlineExceeded, "The RPC deadline elapsed.");
}
