using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace SharpLink;

public sealed partial class PeerSession
{
    private sealed partial class PeerCall
    {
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
            internal SharpLinkNode.CompressedInput? Compressed;
            internal int Received, Remaining, Width, Charged;
            internal bool Claimed, Abandoned, Ended, Decoding, Batch, Refused;
            internal Task? FirstCredit;
            internal Exception? Failure;
        }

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
            CancellationToken callToken, [EnumeratorCancellation] CancellationToken readerToken = default)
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
            // Keep the token supplied by the service to GetAsyncEnumerator
            // separate from the bridge token. An implicitly linked iterator
            // token may still be live behind a blocked application callback.
            using var linked = readerToken.CanBeCanceled && readerToken != callToken
                ? CancellationTokenSource.CreateLinkedTokenSource(WaitToken, callToken, readerToken)
                : CancellationTokenSource.CreateLinkedTokenSource(WaitToken, callToken);
            void CheckReadCancellation()
            {
                // The outbound response has a logical budget that owns
                // classification. A named input has its own local reader.
                if (id != 0)
                {
                    readerToken.ThrowIfCancellationRequested();
                    callToken.ThrowIfCancellationRequested();
                }
                linked.Token.ThrowIfCancellationRequested();
            }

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
                        // A paused caller can resume while an unrelated registration
                        // still prevents its token from reaching the linked reader.
                        // Publish cancellation outside the call and window locks.
                        LogicalBudget?.ObserveCallerCancellation();
                        ValueTask<int> pending;
                        lock (_gate)
                        {
                            CheckReadCancellation();
                            if (_finished || stream.Ended || stream.Abandoned) break;
                            pending = _session._receiveWindow.Acquire(stream, allowBatch);
                        }
                        count = await pending.ConfigureAwait(false);
                        LogicalBudget?.ObserveCallerCancellation();
                        lock (_gate)
                        {
                            CheckReadCancellation();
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
                    try { await PeerWriter.WaitForFlushAsync(flush, linked.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException error) when (error.CancellationToken == linked.Token)
                    {
                        CheckReadCancellation();
                        throw;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        // A pull can resume inside an existing batch without
                        // going through the next credit reservation.
                        LogicalBudget?.ObserveCallerCancellation();
                        byte[]? item = null;
                        SharpLinkNode.CompressedInput? compressed = null;
                        while (true)
                        {
                            ValueTask ready;
                            lock (_gate)
                            {
                                CheckReadCancellation();
                                if (stream.Abandoned) break;
                                item = stream.Items[i];
                                if (item != null)
                                {
                                    stream.Items[i] = null;
                                    compressed = stream.Compressed;
                                    stream.Compressed = null;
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
                            using var decoded = _session.DecodeBusiness(item.AsMemory(2), linked.Token, compressed);
                            value = codec.Deserialize(new ReadOnlySequence<byte>(decoded.Bytes));
                            if (!nullable && value is null)
                                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null stream item.");
                        }
                        catch (OperationCanceledException error) when (error.CancellationToken == linked.Token)
                        {
                            CheckReadCancellation();
                            throw;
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
                        LogicalBudget?.ObserveCallerCancellation();
                        CheckReadCancellation();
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
                            bool moved = await source.MoveNextAsync().ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (!moved) { ended = true; break; }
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
                            token.ThrowIfCancellationRequested();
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
}
