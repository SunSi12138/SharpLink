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

    private sealed class PeerCall : IRpcClientStreamSink, IRpcGeneratedServerBridge, ICallCancellationObserver, IRequestSubmission
    {
        private readonly PeerSession _session;
        private readonly byte _origin;
        private long _id;
        private readonly RpcMethodDescriptor _method;
        private readonly CompressionSendPolicySnapshot? _policy;
        private readonly DeadlineCancellation _stop;
        private readonly CancellationTokenSource? _upload;
        internal CancellationToken UploadToken => _upload?.Token ?? Token;
        // Allocate slot state only for active streams. Never await under _gate.
        private Dictionary<ushort, CreditWindow>? _credits;
        private Dictionary<ushort, Incoming>? _streams;
        private readonly Lock _gate = new();
        private HashSet<ushort>? _endedInputs;

        // The session reader submits grants and exactly one producer consumes
        // them. A second grant cannot extend an unspent window.
        private sealed class CreditWindow
        {
            internal readonly SemaphoreSlim Ready = new(0, 1);
            private int _remaining;
            private bool _started;
            internal int Remaining => Volatile.Read(ref _remaining);

            internal void Grant(int count)
            {
                if (!_started && count != 1 || Interlocked.CompareExchange(ref _remaining, count, 0) != 0)
                    throw PeerFrame.Protocol();
                _started = true;
                Ready.Release();
            }

            internal void Spend() => Interlocked.Decrement(ref _remaining);
        }

        // Only ReceiveWindow touches the per-call and per-stream byte charges
        // and Pending. The remaining stream state belongs to this call's lock.
        internal int ReceiveBytes;
        internal sealed class Incoming(PeerCall owner)
        {
            internal PeerCall Owner => owner;
            internal bool Output => owner._outgoing;
            internal LinkedListNode<ReceiveWindow.Waiter>? Pending;
            internal void Cancel() => owner.Abandon(this);
            internal readonly Channel<byte[]> Items = Channel.CreateBounded<byte[]>(PeerFrame.MaxStreamCredit);
            internal int Remaining, Width, Charged;
            internal bool Claimed, Abandoned, Ended, Decoding, Batch, Refused;
        }
        internal IDisposable? ProducerLease;
        internal bool NeedsInputStop
        {
            get { lock (_gate) return _method.ClientStreamCount > (_endedInputs?.Count ?? 0); }
        }
        private bool _finished;
        private Task? _deadlineReply;
        private PeerReplyMetadata? _metadata;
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
        internal DeadlineCancellation Cancellation => _stop;
        internal CancellationToken WaitToken => _stop.WaitToken;
        private int _submission; // 0 queued, 1 submitted, 2 withdrawn
        bool IRequestSubmission.TrySubmit() =>
            !Token.IsCancellationRequested && Interlocked.CompareExchange(ref _submission, 1, 0) == 0;
        void IRequestSubmission.WriteFailed(Exception error)
        {
            // Unary and client-streaming calls wait directly on the response.
            // The first terminal, including a response before FlushAsync
            // returns, owns the result.
            if (!HasOutput && _method.Kind != RpcMethodKind.OneWay && Result.TrySetException(error))
                _ = Result.Task.Exception;
        }

        internal RpcDeliveryException Disconnected(Exception? cause = null)
            => new(Interlocked.CompareExchange(ref _submission, 2, 0) == 1, cause);
        internal bool TimedOut => _stop.TimedOut;
        internal long Id => _id;
        // Only the session writer assigns an ID under the admission lock.
        // The timer may fire before publication but never reads this ID.
        internal void AssignId(long id)
        {
            if (!_outgoing || _id != 0 || id <= 0) throw new InvalidOperationException();
            _id = id;
        }

        internal PeerCall(PeerSession session, byte origin, long id, RpcMethodDescriptor method,
            TimeSpan remaining, CancellationToken token, CompressionSendPolicySnapshot? policy)
        {
            _policy = policy;
            (_session, _origin, _id, _method) = (session, origin, id, method);
            if (_outgoing) _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _stop = new(remaining, session._node.Clock, token, session._closed.Token,
                separateWait: _outgoing && method.HasClientStreams,
                observer: _outgoing || method.Kind == RpcMethodKind.Unary ? this : null);
            Token = _stop.Token;
            if (_outgoing && method.HasClientStreams && method.Kind != RpcMethodKind.OneWay)
                _upload = CancellationTokenSource.CreateLinkedTokenSource(Token);
        }

        void ICallCancellationObserver.OnCancellation(DeadlineCancellation reason)
        {
            if (_outgoing)
            {
                if (!Result.Task.IsCompleted)
                {
                    // Publish withdrawal before releasing the caller. Prepare
                    // can be suspended in eligibility or a clock callback.
                    Interlocked.CompareExchange(ref _submission, 2, 0);
                    CancelResult(reason);
                }
                return;
            }
            if (!reason.TimedOut) return;
            lock (_gate)
            {
                if (_finished) return;
                _finished = true;
                // A handler can outlive its caller. Report expiry once, but
                // keep the physical call and service lease until it exits.
                _metadata?.Close();
                _deadlineReply = SendTimeoutAsync();
            }
        }

        private async Task SendTimeoutAsync()
        {
            try { await _session._writer.SendError(_origin, _id, Deadline()).ConfigureAwait(false); }
            catch (Exception) { _session.Abort(); }
        }

        internal RpcGeneratedEntryDeadline CreateEntry(SharpLinkCallContextSnapshot context, bool usesContext)
        {
            var entry = new RpcGeneratedEntryDeadline(context, default);
            if (!usesContext || _method.Kind == RpcMethodKind.OneWay) return entry;
            lock (_gate)
            {
                Token.ThrowIfCancellationRequested();
                _metadata = new PeerReplyMetadata(_id, HasOutput, _session._writer.MaxBodySize(PeerOp.Response));
                return entry.WithResponseWriter(_metadata, _id);
            }
        }

        internal Task? CommitResponse()
        {
            lock (_gate)
            {
                _finished = true;
                return _deadlineReply;
            }
        }

        internal byte[] Response(Exception? failure, ReadOnlyMemory<byte> body)
        {
            var metadata = _metadata?.Close();
            if (failure == null) body = _session.EncodeBusiness(body, true, _policy, Token);
            return PeerFrame.Result(failure, body, metadata);
        }

        internal void Cancel() => _stop.Stop();

        internal void FailUpload(Exception error)
        {
            // A terminal response owns the remaining output and its trailers.
            // A producer that exits late must not cancel that output.
            if (UploadToken.IsCancellationRequested || !Result.TrySetException(error)) return;
            _ = Result.Task.Exception;
            CloseReaders(error);
            Cancel();
        }

        internal void Fail(Exception error)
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

        private void CancelResult(DeadlineCancellation reason)
        {
            bool faulted = false;
            if (reason.TimedOut) faulted = Result.TrySetException(Deadline());
            else if (reason.CallerCancellation is { IsCancellationRequested: true } caller)
                Result.TrySetCanceled(caller);
            else if (_session._closed.IsCancellationRequested) faulted = Result.TrySetException(Disconnected());
            else Result.TrySetCanceled(Token);
            // Cancellation can race admission, even before the writer is
            // obtained and the reply can be awaited.
            if (faulted) _ = Result.Task.Exception;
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
            if (Token.IsCancellationRequested && !Result.Task.IsCompleted) CancelResult(_stop);
            if (!Result.TrySetResult(result)) return;
            if (_upload != null) CancelObserved(_upload);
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
                _finished = true;
                if (_streams != null)
                    foreach (var stream in _streams.Values)
                    {
                        stream.Items.Writer.TryComplete(error);
                        _session._receiveWindow.Withdraw(stream);
                    }
            }
        }

        private Incoming GetStream(ushort id)
        {
            lock (_gate)
            {
                _streams ??= [];
                if (!_streams.TryGetValue(id, out var stream))
                    _streams.Add(id, stream = new(this));
                if (_finished) stream.Items.Writer.TryComplete();
                return stream;
            }
        }

        private CreditWindow Credit(ushort id)
        {
            lock (_gate)
            {
                _credits ??= [];
                if (!_credits.TryGetValue(id, out var signal))
                    _credits.Add(id, signal = new());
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
                int count = frame.CreditCount;
                if (count != 1 && _session._compression != null) throw PeerFrame.Protocol();
                Credit(stream).Grant(count);
                return;
            }
            var input = GetStream(stream);
            lock (_gate)
            {
                if (_finished || Token.IsCancellationRequested) return;
                if (input.Ended) throw PeerFrame.Protocol();
                if (frame.Kind == PeerOp.End)
                {
                    if (stream != 0) (_endedInputs ??= []).Add(stream);
                    input.Ended = true;
                    input.Items.Writer.TryComplete();
                    _session._receiveWindow.Withdraw(input);
                    return;
                }
                if (input.Remaining == 0 || input.Width != 0 && frame.Body.Length != input.Width)
                    throw PeerFrame.Protocol();
                --input.Remaining;
                // Already authorized items can arrive after a named input was
                // dropped. Never retain them or grant more credit for that slot.
                if (!input.Abandoned && !input.Items.Writer.TryWrite(frame.Body)) throw PeerFrame.Protocol();
            }
        }

        private void Abandon(Incoming input)
        {
            lock (_gate)
            {
                input.Abandoned = true;
                while (input.Items.Reader.TryRead(out _)) { }
                // A decoder may still own the item it removed from the channel.
                if (!input.Decoding) _session._receiveWindow.Release(input);
            }
        }

        // Failing just the new read would still strand a handler awaiting
        // Task.WhenAll while another producer waits for this stream's turn.
        // Only an impossible grant ends sibling reads. Disposing or cancelling
        // a single reader still abandons just that input.
        private void RefuseDependentReads()
        {
            foreach (var stream in _streams!.Values)
            {
                if (!stream.Claimed || stream.Abandoned || stream.Ended) continue;
                stream.Refused = true;
                Abandon(stream);
                stream.Items.Writer.TryComplete();
            }
        }

        private void ReleaseReaders()
        {
            lock (_gate)
                if (_streams != null)
                    foreach (var input in _streams.Values) Abandon(input);
        }

        internal void Finish()
        {
            CloseReaders(null);
            Cancel();
            ReleaseReaders();
            _upload?.Dispose();
            _stop.Dispose();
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

        // The built-in value scalars have fixed wire layouts. Measure the
        // trusted codec once, including nullable markers (not CLR padding).
        // Never invoke a caller-supplied codec to estimate an unseen item.
        private static class Scalar<T>
        {
            internal static readonly int Size = Measure();

            private static int Measure()
            {
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>() || SharedRpcCodec<T>.Instance is not { } codec)
                    return 0;
                var writer = new ArrayBufferWriter<byte>(32);
                codec.Serialize(default!, writer);
                return writer.WrittenCount;
            }
        }

        private int ItemWidth<T>(IRpcCodec<T> codec)
        {
            // A negotiated compression envelope does not guarantee a fixed
            // encoded size, even for a fixed-width logical value.
            if (_session._compression != null) return 0;
            int size = codec switch
            {
                SharpLink.Client.IScalarStreamCodec scalar => scalar.ScalarBytes,
                EnumCodec<T> => Unsafe.SizeOf<T>(),
                _ when ReferenceEquals(SharedRpcCodec<T>.Instance, codec) => Scalar<T>.Size,
                _ => 0
            };
            return size == 0 ? 0 : size + sizeof(ushort);
        }

        internal async IAsyncEnumerable<T> ReadStream<T>(ushort id, IRpcCodec<T> codec, bool nullable,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var stream = GetStream(id);
            var width = ItemWidth(codec);
            lock (_gate)
            {
                if (stream.Claimed) throw new InvalidOperationException("A stream slot already has a reader.");
                stream.Claimed = true;
                stream.Width = width;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(WaitToken, cancellationToken);
            // A service can pause a named input after an item and cancel just
            // its enumeration token. Discard that batch without waiting for
            // another MoveNext, disposal or the other input slots to finish.
            using var drop = linked.Token.UnsafeRegister(static state => ((Incoming)state!).Cancel(), stream);
            var input = stream.Items.Reader;
            var grant = PeerFrame.Credit(_origin, _id, id, 1);
            bool canBatch = width != 0 && ReferenceEquals(SharedRpcCodec<T>.Instance, codec);
            bool allowBatch = false;
            while (!input.Completion.IsCompleted)
            {
                ValueTask<int> pending;
                lock (_gate)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (_finished || stream.Ended || stream.Abandoned) break;
                    pending = _session._receiveWindow.Acquire(stream, allowBatch);
                }
                int count = await pending.ConfigureAwait(false);
                bool consumed = false;
                try
                {
                    Task flush;
                    lock (_gate)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (_finished || stream.Ended || stream.Abandoned) break;
                        if (count < 0)
                        {
                            RefuseDependentReads();
                            break;
                        }
                        stream.Remaining = count;
                        if (grant.CreditCount != count) grant = PeerFrame.Credit(_origin, _id, id, count);
                        flush = _session._writer.SendControl(grant, linked.Token);
                    }
                    await PeerWriter.WaitForFlushAsync(flush, linked.Token).ConfigureAwait(false);
                    for (int i = 0; i < count; i++)
                    {
                        if (!await input.WaitToReadAsync(linked.Token).ConfigureAwait(false)) break;
                        byte[]? item;
                        lock (_gate)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            if (stream.Abandoned) break;
                            if (!input.TryRead(out item)) throw PeerFrame.Protocol();
                            stream.Decoding = true;
                        }
                        T? value;
                        try
                        {
                            using var decoded = _session.DecodeBusiness(item.AsMemory(2), linked.Token);
                            value = codec.Deserialize(new ReadOnlySequence<byte>(decoded.Bytes));
                            if (!nullable && value is null)
                                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null stream item.");
                        }
                        finally
                        {
                            lock (_gate)
                            {
                                stream.Decoding = false;
                                consumed = i + 1 == count;
                                if (consumed || stream.Abandoned) _session._receiveWindow.Release(stream);
                            }
                        }
                        linked.Token.ThrowIfCancellationRequested();
                        if (stream.Refused) break;
                        yield return value!;
                        allowBatch = canBatch;
                    }
                }
                finally
                {
                    if (!consumed) Abandon(stream);
                }
            }
            await input.Completion.ConfigureAwait(false);
            if (stream.Refused)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    "Insufficient receive capacity for dependent streams.");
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
                    FailUpload(error);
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
            // The generated upload writer has already pinned its module and
            // pipeline. Do not let synchronous user enumeration block receipt
            // of an early reply or the start of a sibling input.
            if (_outgoing) await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            token.ThrowIfCancellationRequested();
            await using var source = stream.GetAsyncEnumerator(token);
            try
            {
                var credits = Credit(id);
                int width = 0;
                while (true)
                {
                    await credits.Ready.WaitAsync(token).ConfigureAwait(false);
                    int count = credits.Remaining;
                    if (count > 1 && (width == 0 || width > _session._maxPayload / count))
                        throw PeerFrame.Protocol();
                    // A very small send budget must still be able to stream one
                    // item at a time. Never queue more than the granted window.
                    var limits = _session._node.Limits;
                    bool pipeline = count > 1 && (width + 16) * count <=
                        limits.SendBytes - limits.ControlReserve - limits.ResponseReserve;
                    PeerWriter.ItemWindow? pending = null;
                    bool ended = false;
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!await source.MoveNextAsync().ConfigureAwait(false)) { ended = true; break; }
                            token.ThrowIfCancellationRequested();
                            var pool = _session._node.RuntimeContext.Buffers;
                            var writer = pool.Rent(_session._maxPayload);
                            byte[] body;
                            try
                            {
                                codec.Serialize(source.Current, writer);
                                var encoded = _session.EncodeBusiness(writer.WrittenMemory, !_outgoing, _policy, token);
                                body = new byte[encoded.Length + 2];
                                BinaryPrimitives.WriteUInt16LittleEndian(body, id);
                                encoded.CopyTo(body.AsMemory(2));
                            }
                            finally { pool.Return(writer); }
                            // The receiver establishes eligibility from its own codec.
                            // A dynamic sender may expose the same scalar through a
                            // JSON or object wrapper. Its first wire item pins the width.
                            if (width == 0) width = body.Length;
                            if (count > 1 && body.Length != width) throw PeerFrame.Protocol();
                            credits.Spend();
                            var item = new PeerFrame(PeerOp.Item, _origin, _id, body);
                            if (pipeline) _session._writer.SendItem(item, pending ??= new());
                            else await _session._writer.Send(item).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        // Neither an End nor an error response may overtake a
                        // previously submitted item on a different writer lane.
                        if (pending != null) await pending.Finish().ConfigureAwait(false);
                    }
                    if (ended) break;
                }
            }
            catch (Exception error)
            {
                // A generated writer awaits all named inputs. Signal the first
                // fault before disposal, independently of other producers.
                if (_outgoing) FailUpload(error);
                throw;
            }
            var end = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(end, id);
            await _session._writer.Send(new(PeerOp.End, _origin, _id, end)).ConfigureAwait(false);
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
            _ = RejectBeforeDispatchAsync(frame.Id, error);
        }
    }

    private async Task RejectBeforeDispatchAsync(long id, Exception error)
    {
        // AcceptCall still owns the admission lock. Register before returning
        // to the reader so Drained cannot pass a queued rejection.
        using var pending = BeginControl();
        try { await _writer.SendError(Remote, id, error).ConfigureAwait(false); }
        catch (Exception) { Abort(); }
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
                    flush = call.CommitResponse() ?? _writer.SendError(Remote, call.Id, call.TimedOut ? Deadline() : error, admission: true);
                else if (call.NeedsInputStop) flush = _writer.SendControl(new(PeerOp.Cancel, Remote, call.Id, []));
                return;
            }
            NodeTelemetry.Lease(1);
            var buffer = pool.Rent(_maxPayload);
            PeerPayload? owner = null;
            try
            {
                Exception? failure = null;
                try
                {
                    call.Token.ThrowIfCancellationRequested();
                    // The eight-byte form has no business envelope, even when
                    // compression was selected. Longer requests must still carry
                    // the negotiated discriminator for an empty argument list.
                    using var decoded = bytes == sizeof(ulong) ? new DecodedPayload(default) :
                        DecodeBusiness(args.First, call.Token);
                    args = new ReadOnlySequence<byte>(decoded.Bytes);
                    await lease.ActivateAsync(SessionId).ConfigureAwait(false);
                    var deadline = call.CreateEntry(context, lease.Method.UsesCallContextValue);
                    await lease.ExecuteAsync(call, call.Id, args, buffer, call.Token, deadline)
                        .ConfigureAwait(false);
                }
                catch (Exception error) { failure = call.TimedOut ? Deadline() : error; }
                if (call.TimedOut || context.LocalRpcDeadline.IsExpired(_node.Clock)) failure = Deadline();
                terminal = failure;
                if (method.Kind == RpcMethodKind.OneWay)
                {
                    if (call.NeedsInputStop) flush = _writer.SendControl(new(PeerOp.Cancel, Remote, call.Id, []));
                }
                else
                {
                    byte[] response;
                    if (failure == null && _compression == null && PeerPayload.ShouldRetain(buffer))
                        owner = new(pool, buffer);
                    try { response = call.Response(failure, failure == null && owner == null ? buffer.WrittenMemory : default); }
                    catch (Exception error) { terminal = error; response = PeerFrame.Result(error); }
                    if (call.CommitResponse() is { } expired)
                    {
                        flush = expired;
                        terminal = Deadline();
                        if (!_closed.IsCancellationRequested) lease.CompleteHealth(terminal, call.Token, true);
                        return;
                    }
                    if (call.TimedOut && terminal is not SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                    {
                        terminal = Deadline();
                        response = PeerFrame.Result(terminal);
                    }
                    if (response.Length > _writer.MaxBodySize(PeerOp.Response) - (terminal == null ? owner?.Length ?? 0 : 0))
                    {
                        terminal = PeerWriter.Capacity();
                        response = PeerFrame.Result(terminal);
                    }
                    if (!_closed.IsCancellationRequested)
                        lease.CompleteHealth(terminal, call.Token, call.TimedOut);
                    try { flush = _writer.Send(new(PeerOp.Response, Remote, call.Id, response, terminal == null ? owner : null)); }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                    {
                        terminal ??= error;
                        flush = _writer.SendError(Remote, call.Id, terminal);
                    }
                }
            }
            finally
            {
                if (owner == null) pool.Return(buffer);
                else owner.Dispose();
            }
        }
        catch (Exception error) { terminal = error; Abort(); }
        finally
        {
            Interlocked.Add(ref _buffered, -bytes);
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Service release failed: {0}", ex); }
            // The writer owns the response until flush. Keep the physical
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
