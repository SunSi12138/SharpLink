namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal ValueTask SendClientStreamChunkAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcCodec<T> codec,
        IRpcSizedCodec<T>? exactSizeCodec,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken,
        ClientSizedCreditMode<T> sizedCreditMode = default,
        bool returnOnCancel = false)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (returnOnCancel && terminalToken.IsCancellationRequested)
            return ValueTask.CompletedTask;
        ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);

        if (exactSizeCodec is not null &&
            exactSizeCodec.TryGetEncodedSize(item, out var knownEncodedBytes, out var sizedSnapshot))
        {
            if (!sizedCreditMode.PoolOnSuspension)
                return SendClientStreamChunkKnownSizeAsync(requestId, streamId, item, exactSizeCodec,
                    knownEncodedBytes, sizedSnapshot, deadline, timeProvider, terminalToken, returnOnCancel);

            // The producer consumes the receipt before moving to the next item.
            // Keep acquisition inside the method: synchronous credit never rents a box.
            return SendEligibleClientSizedChunkAsync(requestId, streamId, item, exactSizeCodec,
                knownEncodedBytes, sizedSnapshot, deadline, timeProvider, terminalToken, returnOnCancel);
        }

        return SendClientUnsizedStreamChunkAsync(
            requestId,
            streamId,
            item,
            codec,
            deadline,
            timeProvider,
            terminalToken);
    }

    private ValueTask<bool> TryAcquireStreamSendCreditAsync(
        long requestId, ushort streamId, int encodedBytes, CancellationToken cancellationToken,
        bool allowSizedCreditSlot = false)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController;
        if (controller is null)
            return ValueTask.FromResult(!cancellationToken.IsCancellationRequested);
        return controller.TryAcquireSendCreditAsync(
            requestId, streamId, encodedBytes, cancellationToken, allowSizedCreditSlot);
    }

    internal void SendClientStreamComplete(
        long requestId,
        ushort streamId,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var writer = RentFrameWriter();
        var ownsWriter = true;
        try
        {
            using (writer.BeginPacketScope(
                       ProtocolV2FrameType.StreamComplete,
                       ProtocolV2FrameFlags.None,
                       unchecked((ulong)requestId)))
            {
                var idSpan = writer.GetSpan(sizeof(ushort));
                BinaryPrimitives.WriteUInt16LittleEndian(idSpan, streamId);
                writer.Advance(sizeof(ushort));
            }

            try
            {
                // This is the clean-EOF publication commit. User production may have finished
                // before the call became terminal, so re-arbitrate immediately before enqueue.
                ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);
                ownsWriter = false;
                SendPacket(writer);
            }
            finally
            {
                CompleteSendStream(requestId, streamId);
            }
        }
        finally
        {
            if (ownsWriter)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    internal void SendClientStreamError(
        long requestId,
        ushort streamId,
        SharpLinkException exception,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
    {
        try { PublishClientStreamError(requestId, streamId, exception, deadline, timeProvider, terminalToken); }
        finally { CompleteSendStream(requestId, streamId, exception); }
    }

    internal void PublishClientStreamError(
        long requestId,
        ushort streamId,
        SharpLinkException exception,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var writer = CreateInputErrorPacket(requestId, streamId, exception);
        try
        {
            ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(writer, failure);
            throw;
        }
        SendPacket(writer);
    }

    // The pending slot has been claimed. This terminal is the only possible
    // input error on the wire. Wait for this frame's own physical receipt,
    // including reverse forwarding, before sending the call-wide Cancel.
    internal async ValueTask FlushFailedInputAsync(long requestId, ushort streamId, Exception failure)
    {
        var waiting = Interlocked.Increment(ref _waitingCancels);
        try
        {
            if (waiting > RuntimeContext.Protocol.MaxPendingRequestsPerConnection)
                throw CreateSendEnqueueFailure(SendEnqueueResult.Full);
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(30), RuntimeContext.TimeProvider);
            IRpcByteBufferWriter writer;
            try
            {
                writer = CreateInputErrorPacket(requestId, streamId, failure as SharpLinkException ??
                    new SharpLinkException(SharpLinkErrorCode.Internal, "Internal client stream error.", failure));
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                // Even if reading a user exception's Message failed, Cancel is still owed.
                return;
            }

            try
            {
                await SendPacketAsync(writer, waitForCapacity: false, forceFlush: true, timer.Token).ConfigureAwait(false);
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity && IsConnected)
            {
                // No error frame was admitted. Cancel uses the reserved control capacity.
            }
        }
        finally { Interlocked.Decrement(ref _waitingCancels); }
    }

    private IRpcByteBufferWriter CreateInputErrorPacket(long requestId, ushort streamId, SharpLinkException exception)
    {
        var writer = RentFrameWriter();
        try
        {
            var packet = writer.BeginPacket(
                ProtocolV2FrameType.StreamComplete,
                ProtocolV2FrameFlags.Error,
                unchecked((ulong)requestId));
            var idSpan = writer.GetSpan(sizeof(ushort));
            BinaryPrimitives.WriteUInt16LittleEndian(idSpan, streamId);
            writer.Advance(sizeof(ushort));
            ProtocolV2PayloadCodec.WriteError(
                writer,
                exception.Code,
                exception.Message,
                RuntimeContext.Protocol.MaxErrorMessageBytes,
                out var truncated);
            writer.EndPacket(packet);
            if (truncated)
                writer.WrittenSpan[packet.StartOffset + 2] |= (byte)ProtocolV2FrameFlags.Truncated;
            return writer;
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(writer, failure);
            throw;
        }
    }

    private async ValueTask SendClientStreamChunkKnownSizeAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcSizedCodec<T> sizedCodec,
        int encodedBytes,
        IRpcSizedCodecSnapshot? sizedSnapshot,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken,
        bool returnOnCancel)
    {
        var creditBytes = Math.Max(1, encodedBytes);
        var creditAcquired = false;
        IRpcByteBufferWriter? writer = null;
        var ownsWriter = true;
        var operationFailed = false;
        try
        {
            if (returnOnCancel)
            {
                if (!await TryAcquireStreamSendCreditAsync(
                        requestId, streamId, creditBytes, terminalToken).ConfigureAwait(false))
                {
                    ReleaseFailedClientSizedSnapshot(sizedCodec, sizedSnapshot);
                    sizedSnapshot = null;
                    return;
                }
            }
            else
            {
                await AcquireStreamSendCreditAsync(
                    requestId,
                    streamId,
                    creditBytes,
                    terminalToken).ConfigureAwait(false);
            }
            creditAcquired = true;

            if (!TryPublishClientSizedChunkCore(requestId, streamId, item, sizedCodec, encodedBytes,
                    deadline, timeProvider, terminalToken, returnOnCancel, ref sizedSnapshot, ref writer, ref ownsWriter))
            {
                creditAcquired = false;
                ReturnUnsentStreamCredit(requestId, streamId, creditBytes);
            }
        }
        catch
        {
            operationFailed = true;
            if (creditAcquired)
                ReturnUnsentStreamCredit(requestId, streamId, creditBytes);
            throw;
        }
        finally
        {
            try
            {
                if (sizedSnapshot is not null)
                {
                    var snapshotToRelease = sizedSnapshot;
                    sizedSnapshot = null;
                    try
                    {
                        sizedCodec.ReleaseSnapshot(snapshotToRelease);
                    }
                    catch when (operationFailed)
                    {
                        // Cleanup must not replace the serialization or credit failure.
                    }
                }
            }
            finally
            {
                if (ownsWriter && writer is not null)
                    RuntimeContext.Buffers.Return(writer);
            }
        }
    }

    internal readonly struct ClientSizedCreditMode<T>
    {
        // The compiler's state machine is declared in this assembly and closes
        // over T only. Do not give BCL caches a collectible closed state machine.
        private static readonly bool CanPool = typeof(T).IsValueType &&
            !typeof(RpcSession).Assembly.IsCollectible && !typeof(T).IsCollectible;

        private ClientSizedCreditMode(bool poolOnSuspension) => PoolOnSuspension = poolOnSuspension;

        internal bool PoolOnSuspension { get; }

        // Resolve this once when starting the serial generated producer, not per item.
        internal static ClientSizedCreditMode<T> ForSerialGeneratedProducer(bool eligible)
            => eligible && CanPool ? new(true) : default;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendEligibleClientSizedChunkAsync<T>(
        long requestId, ushort streamId, T item, IRpcSizedCodec<T> sizedCodec, int encodedBytes,
        IRpcSizedCodecSnapshot? sizedSnapshot, RpcDeadline deadline, TimeProvider timeProvider,
        CancellationToken terminalToken, bool returnOnCancel)
    {
        var creditBytes = Math.Max(1, encodedBytes);
        var creditAcquired = false;
        IRpcByteBufferWriter? writer = null;
        var ownsWriter = true;
        try
        {
            // This qualified serial producer consumes the inner receipt before
            // publishing or advancing, independently of the outer pooled receipt.
            if (returnOnCancel)
            {
                if (!await TryAcquireStreamSendCreditAsync(requestId, streamId, creditBytes, terminalToken,
                        allowSizedCreditSlot: true).ConfigureAwait(false))
                {
                    ReleaseFailedClientSizedSnapshot(sizedCodec, sizedSnapshot);
                    return;
                }
            }
            else
            {
                await AcquireStreamSendCreditAsync(requestId, streamId, creditBytes, terminalToken,
                    allowSizedCreditSlot: true).ConfigureAwait(false);
            }
            creditAcquired = true;
            if (!TryPublishClientSizedChunkCore(requestId, streamId, item, sizedCodec, encodedBytes,
                    deadline, timeProvider, terminalToken, returnOnCancel, ref sizedSnapshot, ref writer, ref ownsWriter))
            {
                creditAcquired = false;
                ReturnUnsentStreamCredit(requestId, streamId, creditBytes);
            }
        }
        catch
        {
            try
            {
                if (creditAcquired)
                    ReturnUnsentStreamCredit(requestId, streamId, creditBytes);
            }
            finally { ReleaseFailedClientSizedSnapshot(sizedCodec, sizedSnapshot); }
            throw;
        }
        finally
        {
            if (ownsWriter && writer is not null)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    private bool TryPublishClientSizedChunkCore<T>(
        long requestId, ushort streamId, T item, IRpcSizedCodec<T> sizedCodec, int encodedBytes,
        RpcDeadline deadline, TimeProvider timeProvider, CancellationToken terminalToken,
        bool returnOnCancel, ref IRpcSizedCodecSnapshot? sizedSnapshot, ref IRpcByteBufferWriter? writer, ref bool ownsWriter)
    {
        if (returnOnCancel && terminalToken.IsCancellationRequested)
        {
            ReleaseFailedClientSizedSnapshot(sizedCodec, sizedSnapshot);
            sizedSnapshot = null;
            return false;
        }
        writer = RentSizedStreamItemFrameWriter(encodedBytes);
        WriteStreamPrefix(writer, requestId, streamId, encodedBytes);
        sizedCodec.SerializeSized(item, writer, encodedBytes, sizedSnapshot);
        if (sizedSnapshot is not null)
        {
            var snapshotToRelease = sizedSnapshot;
            sizedSnapshot = null;
            sizedCodec.ReleaseSnapshot(snapshotToRelease);
        }

        var actualEncodedBytes = writer.WrittenCount - ProtocolV3Constants.HeaderBytes - sizeof(ushort);
        if (actualEncodedBytes != encodedBytes)
            throw new InvalidOperationException("Client stream item size differed after credit was acquired.");
        if (returnOnCancel && terminalToken.IsCancellationRequested)
            return false;
        ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);
        ownsWriter = false;
        SendPacket(writer);
        return true;
    }

    private static void ReleaseFailedClientSizedSnapshot<T>(
        IRpcSizedCodec<T> codec, IRpcSizedCodecSnapshot? snapshot)
    {
        if (snapshot is null)
            return;
        try { codec.ReleaseSnapshot(snapshot); }
        catch { /* Cleanup must not replace the serialization or credit failure. */ }
    }

    private ValueTask SendClientUnsizedStreamChunkAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcCodec<T> codec,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
    {
        IRpcByteBufferWriter? writer = null;
        var ownsWriter = true;
        var creditAcquired = false;
        try
        {
            if (Volatile.Read(ref _terminal) is { } terminal)
                throw terminal.Exception;
            ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);

            writer = RentFrameWriter();
            var encodedBytes = WriteUnsizedStreamItem(writer, requestId, streamId, in item, codec);
            ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);

            if (!HasStreamFlowControl ||
                TryAcquireStreamSendCredit(requestId, streamId, encodedBytes))
            {
                creditAcquired = HasStreamFlowControl;
                try
                {
                    ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);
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

            var budget = GetOrCreatePreCreditSerializedBudget();
            var pendingBudget = budget.AcquireAsync(
                requestId,
                streamId,
                encodedBytes,
                terminalToken);
            ownsWriter = false;
            return AwaitClientPreCreditBudgetAndFlowCreditAsync(
                pendingBudget,
                writer,
                requestId,
                streamId,
                encodedBytes,
                budget,
                deadline,
                timeProvider,
                terminalToken);
        }
        finally
        {
            if (ownsWriter && writer is not null)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    // Each generated input pump consumes the pending receipt once, before
    // moving its source or ending its lifetime. The frame itself is non-generic.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitClientPreCreditBudgetAndFlowCreditAsync(
        ValueTask pendingBudget,
        IRpcByteBufferWriter writer,
        long requestId,
        ushort streamId,
        int encodedBytes,
        PreCreditSerializedBudget budget,
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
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
                terminalToken).ConfigureAwait(false);
            creditAcquired = true;

            budget.Release(encodedBytes);
            ownsBudget = false;

            ThrowIfClientStreamPublicationRejected(deadline, timeProvider, terminalToken);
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

    private static void ThrowIfClientStreamPublicationRejected(
        RpcDeadline deadline,
        TimeProvider timeProvider,
        CancellationToken terminalToken)
    {
        terminalToken.ThrowIfCancellationRequested();
        if (deadline.IsExpired(timeProvider))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "RPC deadline exceeded during client stream publication.");
        }
    }
}
