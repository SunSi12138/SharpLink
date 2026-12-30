namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private readonly Lock _preCreditSerializedBudgetGate = new();
    private PreCreditSerializedBudget? _preCreditSerializedBudget;

    internal ValueTask SendUnsizedStreamChunkAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcCodec<T> codec,
        CancellationToken cancellationToken,
        RpcDeadline deadline = default,
        TimeProvider? deadlineTimeProvider = null,
        IGeneratedOutputStop? outputStop = null)
    {
        ArgumentNullException.ThrowIfNull(codec);
        return SerializeUnsizedStreamChunk(
            requestId,
            streamId,
            item,
            codec,
            cancellationToken,
            deadline,
            deadlineTimeProvider,
            outputStop);
    }

    internal long PreCreditSerializedBytes
        => Volatile.Read(ref _preCreditSerializedBudget)?.ReservedBytes ?? 0;

    internal long PreCreditSerializedByteLimit
        => Volatile.Read(ref _preCreditSerializedBudget)?.MaxBytes ?? 0;

    internal int PreCreditSerializedWaiterCount
        => Volatile.Read(ref _preCreditSerializedBudget)?.WaiterCount ?? 0;

    internal void CompletePreCreditSendStream(
        long requestId,
        ushort streamId,
        Exception? exception = null)
        => Volatile.Read(ref _preCreditSerializedBudget)?
            .CompleteStream(requestId, streamId, exception);

    private const int StreamPrefixBytes = ProtocolV3Constants.HeaderBytes + sizeof(ushort);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteStreamPrefix(
        IRpcByteBufferWriter writer, long requestId, ushort streamId, int? encodedBytes = null)
    {
        // A sized codec gets four scratch bytes and its exact wire length. For
        // other codecs reserve only the prefix and fill in the length afterwards.
        var reservation = StreamPrefixBytes;
        var payloadLength = 0;
        if (encodedBytes is { } size)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(size);
            reservation = checked(StreamPrefixBytes + size + 4);
            payloadLength = sizeof(ushort) + size;
        }

        var span = writer.GetSpan(reservation);
        ProtocolV3FrameWriter.WriteHeader(span, ProtocolV2FrameType.StreamData, ProtocolV2FrameFlags.None,
            RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.StreamData),
            payloadLength, unchecked((ulong)requestId));
        BinaryPrimitives.WriteUInt16LittleEndian(span[ProtocolV3Constants.HeaderBytes..], streamId);
        writer.Advance(StreamPrefixBytes);
    }

    private static int WriteUnsizedStreamItem<T>(
        IRpcByteBufferWriter writer, long requestId, ushort streamId, in T item, IRpcCodec<T> codec)
    {
        WriteStreamPrefix(writer, requestId, streamId);
        codec.Serialize(in item, writer);
        // Serialization can grow the writer. Backfill through its current storage.
        var frame = writer.WrittenSpan;
        BinaryPrimitives.WriteInt32LittleEndian(frame[4..], frame.Length - ProtocolV3Constants.HeaderBytes);
        return Math.Max(1, frame.Length - StreamPrefixBytes);
    }

    private ValueTask SerializeUnsizedStreamChunk<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcCodec<T> codec,
        CancellationToken cancellationToken,
        RpcDeadline deadline,
        TimeProvider? deadlineTimeProvider,
        IGeneratedOutputStop? outputStop)
    {
        IRpcByteBufferWriter? writer = null;
        var ownsWriter = true;
        var creditAcquired = false;
        try
        {
            if (Volatile.Read(ref _terminal) is { } terminal)
                throw terminal.Exception;
            cancellationToken.ThrowIfCancellationRequested();

            writer = RentFrameWriter();
            var encodedBytes = WriteUnsizedStreamItem(writer, requestId, streamId, in item, codec);
            cancellationToken.ThrowIfCancellationRequested();

            if (!HasStreamFlowControl ||
                TryAcquireStreamSendCredit(requestId, streamId, encodedBytes, outputStop))
            {
                creditAcquired = HasStreamFlowControl;
                try
                {
                    ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider);
                    ownsWriter = false;
                    SendPacket(writer);
                }
                catch
                {
                    if (creditAcquired)
                        ReturnUnsentStreamCredit(requestId, streamId, encodedBytes);
                    throw;
                }
                return ValueTask.CompletedTask;
            }

            // Only writers that are known to require asynchronous flow-credit admission are
            // charged to the pre-credit budget. Fast consumers therefore execute the same single
            // flow-controller lock/reserve as dev and never touch the byte budget.
            var budget = GetOrCreatePreCreditSerializedBudget();
            var pendingBudget = budget.AcquireAsync(
                requestId,
                streamId,
                encodedBytes,
                cancellationToken,
                outputStop);
            ownsWriter = false;
            return AwaitPreCreditBudgetAndFlowCreditAsync(
                pendingBudget,
                writer,
                requestId,
                streamId,
                encodedBytes,
                budget,
                cancellationToken,
                deadline,
                deadlineTimeProvider,
                outputStop);
        }
        finally
        {
            if (ownsWriter && writer is not null)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    // The pump consumes this source once: directly, through its system-clock send
    // receipt, or through the Task that keeps physical ownership past logical exit.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitPreCreditBudgetAndFlowCreditAsync(
        ValueTask pendingBudget,
        IRpcByteBufferWriter writer,
        long requestId,
        ushort streamId,
        int encodedBytes,
        PreCreditSerializedBudget budget,
        CancellationToken cancellationToken,
        RpcDeadline deadline,
        TimeProvider? deadlineTimeProvider,
        IGeneratedOutputStop? outputStop)
    {
        var ownsWriter = true;
        var ownsBudget = false;
        var creditAcquired = false;
        try
        {
            await pendingBudget.ConfigureAwait(false);
            ownsBudget = true;

            await AcquireStreamSendCreditAsync(
                requestId,
                streamId,
                encodedBytes,
                cancellationToken,
                outputStop: outputStop).ConfigureAwait(false);
            creditAcquired = true;

            budget.Release(encodedBytes);
            ownsBudget = false;

            ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider);
            ownsWriter = false;
            SendPacket(writer);
        }
        catch
        {
            if (creditAcquired)
                ReturnUnsentStreamCredit(requestId, streamId, encodedBytes);
            throw;
        }
        finally
        {
            if (ownsBudget)
                budget.Release(encodedBytes);
            if (ownsWriter)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    private bool TryAcquireStreamSendCredit(long requestId, ushort streamId, int encodedBytes,
        IGeneratedOutputStop? outputStop = null)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController;
        return controller is null || controller.TryAcquireSendCredit(requestId, streamId, encodedBytes, outputStop);
    }

    private PreCreditSerializedBudget GetOrCreatePreCreditSerializedBudget()
    {
        var budget = Volatile.Read(ref _preCreditSerializedBudget);
        if (budget is not null)
            return budget;

        lock (_preCreditSerializedBudgetGate)
        {
            budget = _preCreditSerializedBudget;
            if (budget is not null)
                return budget;

            // This is a local process-memory policy. It must not depend on either the configured
            // or negotiated connection receive window, which controls peer-visible wire credit.
            var maxBytes = RuntimeContext.FlowControl.MaxPreCreditSerializedBytes;

            // A queued budget waiter already owns a serialized writer, so waiter count is part of
            // the memory envelope. Bound queued backing to roughly one additional configured
            // budget worth of max-size frames (or one frame when the local budget is smaller than
            // a legal frame). Oversized sole-owner semantics remain enforced by the byte budget.
            var maxFrameBytes = Math.Max(1, NegotiatedMaxFramePayloadBytes);
            var derivedWaiters = Math.Max(1L, (long)maxBytes / maxFrameBytes);
            var maxWaiters = checked((int)Math.Min(
                RuntimeContext.Protocol.MaxConcurrentStreamsPerConnection,
                derivedWaiters));

            budget = new PreCreditSerializedBudget(maxBytes, maxWaiters);
            Volatile.Write(ref _preCreditSerializedBudget, budget);

            _ = _lifetimeToken.UnsafeRegister(
                static state =>
                {
                    var session = (RpcSession)state!;
                    Volatile.Read(ref session._preCreditSerializedBudget)?
                        .Complete(session.GetTerminalException());
                },
                this);
            return budget;
        }
    }
}
