using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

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

    private readonly record struct ReceivedReply(byte[] Body, PeerPayload? Owner)
    {
        internal ReadOnlyMemory<byte> Bytes => Owner == null ? Body : Owner.Bytes;
    }

    private sealed partial class PeerCall : IRpcClientStreamSink, IRpcGeneratedServerBridge, ICallCancellationObserver, IRequestSubmission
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
        private int _endedInputs;

        // A slot has a single waiter. Inspect state and arm or signal under the
        // call lock. No cancellation callback can be left on a previous wait,
        // and the continuation must never run on the session reader.
        internal abstract class StreamSignal : IValueTaskSource
        {
            private ManualResetValueTaskSourceCore<bool> _ready = new() { RunContinuationsAsynchronously = true };
            private bool _waiting;

            internal ValueTask Wait()
            {
                if (_waiting) throw new InvalidOperationException("Concurrent stream waits are forbidden.");
                _ready.Reset();
                _waiting = true;
                return new(this, _ready.Version);
            }

            internal void Wake()
            {
                if (!_waiting) return;
                _waiting = false;
                _ready.SetResult(true);
            }

            void IValueTaskSource.GetResult(short token) => _ready.GetResult(token);
            ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _ready.GetStatus(token);
            void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
                ValueTaskSourceOnCompletedFlags flags) => _ready.OnCompleted(continuation, state, token, flags);
        }

        // The session reader submits grants and exactly one producer consumes
        // them. A second grant cannot extend an unspent window.
        private sealed class CreditWindow(PeerCall owner) : StreamSignal
        {
            private int _remaining;
            private bool _started;
            internal int Remaining => Volatile.Read(ref _remaining);

            internal void Grant(int count)
            {
                lock (owner._gate)
                {
                    if (!_started && count != 1 || Interlocked.CompareExchange(ref _remaining, count, 0) != 0)
                        throw PeerFrame.Protocol();
                    _started = true;
                    Wake();
                }
            }

            internal ValueTask WaitAsync(CancellationToken token)
            {
                lock (owner._gate)
                {
                    token.ThrowIfCancellationRequested();
                    return Remaining > 0 ? default : Wait();
                }
            }

            internal void Cancel() { lock (owner._gate) Wake(); }
            internal void Spend() => Interlocked.Decrement(ref _remaining);
        }

        // A fresh grant is possible only after consuming the previous one.
        // Therefore each slot holds at most one window, in exact wire order.
        [InlineArray(PeerFrame.MaxStreamCredit)]
        internal struct Items
        {
            private byte[]? _first;
        }

        // Only ReceiveWindow touches the per-call and per-stream byte charges
        // and Pending. The remaining stream state belongs to this call's lock.
        internal int ReceiveBytes;
        internal sealed class Incoming(PeerCall owner) : StreamSignal
        {
            internal PeerCall Owner => owner;
            internal bool Output => owner._outgoing;
            internal LinkedListNode<ReceiveWindow.Waiter>? Pending;
            internal void Cancel() => owner.Abandon(this);
            internal Items Items;
            internal int Received, Remaining, Width, Charged;
            internal bool Claimed, Abandoned, Ended, Decoding, Batch, Refused;
            internal Task? FirstCredit;
            internal Exception? Failure;
        }
        internal IDisposable? ProducerLease;
        internal bool NeedsInputStop
        {
            get { lock (_gate) return _method.ClientStreamCount > _endedInputs; }
        }
        private bool _finished;
        private bool _outgoing => _origin == _session._origin;
        private bool HasOutput => _method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        private readonly TaskCompletionSource<ReceivedReply>? _result;
        internal TaskCompletionSource<ReceivedReply> Result => _result ?? throw new InvalidOperationException();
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
            TimeSpan remaining, CancellationToken token, CompressionSendPolicySnapshot? policy)
        {
            _policy = policy;
            (_session, _origin, _id, _method) = (session, origin, id, method);
            if (_outgoing) _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _stop = new(remaining, session._node.Clock, token, session._closed.Token,
                separateWait: _outgoing && method.HasClientStreams,
                observer: this);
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
                // The request may still be flushing. Until ReadStream takes
                // ownership there is no reader cancellation registration.
                if (HasOutput)
                    lock (_gate)
                        if (_streams?[0] is { Claimed: false } output) Abandon(output);
                return;
            }
            if (reason.TimedOut)
                lock (_gate) ExpireInbound();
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

        internal void Complete(ReceivedReply result)
        {
            // A pre-dispatch rejection can arrive before the first upload credit.
            if (_method.Kind == RpcMethodKind.OneWay)
            {
                try { PeerFrame.ReadResult(result.Bytes, out _); }
                catch (Exception error) { Fail(error); return; }
                throw PeerFrame.Protocol();
            }
            if (Token.IsCancellationRequested && !Result.Task.IsCompleted) CancelResult(_stop);
            result.Owner?.Retain();
            if (!Result.TrySetResult(result))
            {
                result.Owner?.Dispose();
                return;
            }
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
                input.Items[input.Received++] = frame.Body;
                input.Wake();
            }
        }

        private void Abandon(Incoming input)
        {
            lock (_gate)
            {
                input.Abandoned = true;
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

        internal static int ItemWidth<T>(PeerSession session, IRpcCodec<T> codec)
        {
            // A negotiated compression envelope does not guarantee a fixed
            // encoded size, even for a fixed-width logical value.
            if (session._compression != null) return 0;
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
            Incoming stream;
            var width = id == 0 ? 0 : ItemWidth(_session, codec);
            lock (_gate)
            {
                stream = GetStream(id);
                if (id == 0) width = stream.Width;
                if (stream.Claimed) throw new InvalidOperationException("A stream slot already has a reader.");
                stream.Claimed = true;
                stream.Width = width;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(WaitToken, cancellationToken);
            // A service can pause a named input after an item and cancel just
            // its enumeration token. Discard that batch without waiting for
            // another MoveNext, disposal or the other input slots to finish.
            using var drop = linked.Token.UnsafeRegister(static state => ((Incoming)state!).Cancel(), stream);
            PeerFrame grant = default;
            bool canBatch = width != 0 && ReferenceEquals(SharedRpcCodec<T>.Instance, codec);
            bool allowBatch = false;
            var first = stream.FirstCredit;
            while (true)
            {
                int count = 1;
                bool consumed = false;
                try
                {
                    Task flush;
                    if (first != null)
                    {
                        // An item and its terminal can already be buffered
                        // before this request's flush continuation runs.
                        flush = first;
                        first = null;
                    }
                    else
                    {
                        ValueTask<int> pending;
                        lock (_gate)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            if (_finished || stream.Ended || stream.Abandoned) break;
                            pending = _session._receiveWindow.Acquire(stream, allowBatch);
                        }
                        count = await pending.ConfigureAwait(false);
                        lock (_gate)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            if (_finished || stream.Ended || stream.Abandoned) break;
                            if (count < 0)
                            {
                                RefuseDependentReads();
                                break;
                            }
                            stream.Received = 0;
                            stream.Remaining = count;
                            if (grant.Body == null || grant.CreditCount != count)
                                grant = PeerFrame.Credit(_origin, _id, id, count);
                            flush = _session._writer.SendControl(grant, linked.Token);
                        }
                    }
                    await PeerWriter.WaitForFlushAsync(flush, linked.Token).ConfigureAwait(false);
                    for (int i = 0; i < count; i++)
                    {
                        byte[]? item = null;
                        while (true)
                        {
                            ValueTask ready;
                            lock (_gate)
                            {
                                linked.Token.ThrowIfCancellationRequested();
                                if (stream.Abandoned) break;
                                item = stream.Items[i];
                                if (item != null)
                                {
                                    stream.Items[i] = null;
                                    stream.Decoding = true;
                                    break;
                                }
                                if (_finished || stream.Ended) break;
                                ready = stream.Wait();
                            }
                            await ready.ConfigureAwait(false);
                        }
                        if (item == null) break;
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
            if (stream.Failure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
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
            => ProduceAsync(streamId, stream, codec, cancellationToken);

        // A built-in fixed-width codec can encode into the final Item body.
        // Keep the real codec (including its nullable and portable layout).
        // Neither a pooled scratch buffer nor a body is held across MoveNext.
        private sealed class ScalarItemWriter : IBufferWriter<byte>
        {
            private Memory<byte> _remaining;

            internal byte[] Encode<T>(ushort id, T value, IRpcCodec<T> codec, int width)
            {
                var body = new byte[width];
                BinaryPrimitives.WriteUInt16LittleEndian(body, id);
                _remaining = body.AsMemory(sizeof(ushort));
                codec.Serialize(value, this);
                if (!_remaining.IsEmpty) throw PeerFrame.Protocol();
                _remaining = default;
                return body;
            }

            public void Advance(int count) => _remaining = _remaining[count..];
            public Memory<byte> GetMemory(int sizeHint = 0) =>
                (uint)sizeHint <= _remaining.Length && !_remaining.IsEmpty ? _remaining : throw PeerFrame.Protocol();
            public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        }

        private byte[] EncodeItem<T>(ushort id, T value, IRpcCodec<T> codec, CancellationToken token)
        {
            var pool = _session._node.RuntimeContext.Buffers;
            var writer = pool.Rent(_session._maxPayload);
            try
            {
                codec.Serialize(value, writer);
                var encoded = _session.EncodeBusiness(writer.WrittenMemory, !_outgoing, _policy, token);
                var body = new byte[encoded.Length + 2];
                BinaryPrimitives.WriteUInt16LittleEndian(body, id);
                encoded.CopyTo(body.AsMemory(2));
                return body;
            }
            finally { pool.Return(writer); }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask ProduceAsync<T>(ushort id, IAsyncEnumerable<T> stream, IRpcCodec<T> codec, CancellationToken token)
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
                using var cancel = token.UnsafeRegister(static state => ((CreditWindow)state!).Cancel(), credits);
                int width = 0;
                ScalarItemWriter? scalar = null;
                while (true)
                {
                    await credits.WaitAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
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
                            var body = scalar != null ? scalar.Encode(id, source.Current, codec, width)
                                : EncodeItem(id, source.Current, codec, token);
                            // A dynamic sender may expose the same scalar through a
                            // JSON or object wrapper. The first wire item pins the
                            // width, but only a trusted codec may use it for writing.
                            if (width == 0)
                            {
                                width = body.Length;
                                if (_session._compression == null && ReferenceEquals(SharedRpcCodec<T>.Instance, codec) &&
                                    Scalar<T>.Size == width - sizeof(ushort) && Scalar<T>.Size > 0)
                                    scalar = new();
                            }
                            if (count > 1 && body.Length != width) throw PeerFrame.Protocol();
                            credits.Spend();
                            var item = new PeerFrame(PeerOp.Item, _origin, _id, body);
                            if (pipeline) QueueStreamItem(item, ref pending);
                            else await SendStreamFrame(item).ConfigureAwait(false);
                        }
                        if (ended && pending != null)
                        {
                            // End uses the same FIFO lane. It consumes no credit
                            // and can share the window receipt if it fits now.
                            try
                            {
                                QueueStreamItem(EndFrame(id), ref pending);
                                return;
                            }
                            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                            {
                                // Retry after releasing this window's byte charge.
                            }
                        }
                    }
                    finally
                    {
                        // A response on another lane must follow every accepted
                        // item and End, even on error or deadline expiry.
                        if (pending != null)
                            await (_outgoing ? pending.Finish() : FinishOutput()).ConfigureAwait(false);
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
            await SendStreamFrame(EndFrame(id)).ConfigureAwait(false);
        }

        private PeerFrame EndFrame(ushort id)
        {
            var end = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(end, id);
            return new(PeerOp.End, _origin, _id, end);
        }
    }

    private void AcceptCall(PeerFrame frame)
    {
        bool reserved = false;
        ReadOnlyMemory<byte> body = frame.Tail == null ? frame.Body : frame.Tail.Bytes;
        try
        {
            if (!IsActive) throw Unavailable();
            if (body.Length is > 8 and < 18) throw PeerFrame.Protocol();
            var route = BinaryPrimitives.ReadUInt64LittleEndian(body.Span);
            var remaining = body.Length == 8 ? _node.Limits.CallTimeout :
                TimeSpan.FromTicks(BinaryPrimitives.ReadInt64LittleEndian(body.Span[8..]));
            if (remaining <= TimeSpan.Zero) throw Deadline();
            if (remaining > _node.Limits.CallTimeout) remaining = _node.Limits.CallTimeout;
            var offset = body.Length == 8 ? 8 : 18;
            SharpLinkMetadata? metadata = null;
            if (offset == 18 && BinaryPrimitives.ReadUInt16LittleEndian(body.Span[16..]) != 0)
            {
                using var reader = PeerFrame.Decode(body);
                reader.BaseStream.Position = 16;
                metadata = PeerFrame.ReadMetadata(reader);
                offset = checked((int)reader.BaseStream.Position);
            }
            var args = new ReadOnlySequence<byte>(body[offset..]);
            (long Contract, long Generation, RpcMethodDescriptor Method) target;
            lock (_bindings)
                if (!Routes.TryGetValue(route, out target))
                    throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The route was retired.");
            EnsureBusinessAllowed(target.Contract);
            reserved = true;
            if (Interlocked.Add(ref _buffered, body.Length) > _node.Limits.ReceiveBytes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Request buffer capacity exhausted.");
            var call = new PeerCall(this, Remote, frame.Id, target.Method, remaining, default, CapturePolicy(true));
            if (!_inbound!.Calls.TryAdd(frame.Id, call)) throw PeerFrame.Protocol();
            var context = new SharpLinkCallContextSnapshot(SessionId, Authentication,
                RpcDeadline.Create(remaining, _node.Clock), _node.Clock, metadata);
            var timing = NodeTelemetry.StartAdmission();
            var pending = _node.AcquireAsync<object>(null, EndpointName, Authentication, SessionId, target.Contract,
                target.Method.MethodId, target.Generation, call.Token, call.Cancellation, timing);
            frame.Tail?.Retain();
            _ = DispatchAsync(call, pending, target.Method, args, body.Length, context, timing, frame.Tail);
        }
        catch (Exception error)
        {
            if (reserved) Interlocked.Add(ref _buffered, -body.Length);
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
        ReadOnlySequence<byte> args, int bytes, SharpLinkCallContextSnapshot context, NodeTelemetry.AdmissionTiming? timing,
        PeerPayload? input)
    {
        // Leave the session reader before any activation, codec or user work.
        await Task.Yield();
        var pool = _node.RuntimeContext.Buffers;
        var trace = NodeTelemetry.Begin(true, method, TransportRole, started: timing?.Started ?? 0);
        RpcServiceCall<object>? lease = null;
        Task? flush = null;
        try
        {
            Exception? failure = null;
            try { lease = await pending.ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
            call.BeginInbound(trace, lease);
            if (lease != null) NodeTelemetry.Lease(1);
            timing?.Publish();
            if (lease == null || call.Token.IsCancellationRequested)
            {
                flush = call.Reply(context, failure, admission: lease == null);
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
                    using var decoded = bytes == sizeof(ulong) ? new DecodedPayload(default) :
                        DecodeBusiness(args.First, call.Token);
                    args = new ReadOnlySequence<byte>(decoded.Bytes);
                    await lease.ActivateAsync(SessionId).ConfigureAwait(false);
                    var deadline = call.CreateEntry(context, lease.Method.UsesCallContextValue);
                    await lease.ExecuteAsync(call, call.Id, args, buffer, call.Token, deadline)
                        .ConfigureAwait(false);
                }
                catch (Exception error) { failure = error; }
                if (failure == null && method.Kind != RpcMethodKind.OneWay &&
                    _compression == null && PeerPayload.ShouldRetain(buffer))
                    owner = new(pool, buffer);
                flush = call.Reply(context, failure, body: failure == null && owner == null ? buffer.WrittenMemory : default,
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
            input?.Dispose();
            Interlocked.Add(ref _buffered, -bytes);
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Service release failed: {0}", ex); }
            // The writer owns the response until flush. Keep the physical
            // call registered until flush, but never charge a completed service
            // and a released scope for time waiting on the transport.
            if (flush != null)
            {
                try { await flush.ConfigureAwait(false); }
                catch (Exception) { Abort(); }
            }
            _inbound!.Calls.TryRemove(call.Id, out _);
            call.Finish();
        }
    }

    internal static SharpLinkException Deadline() => new(SharpLinkErrorCode.DeadlineExceeded, "The RPC deadline elapsed.");
}
