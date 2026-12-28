namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal PooledAsyncStreamDispatcher<T> CreateGeneratedInboundStream<T>(
        long requestId,
        ushort streamId,
        IRpcCodec<T> codec,
        bool payloadNullable,
        CancellationToken cancellationToken)
        => RegisterGeneratedInboundStream(requestId, streamId, codec, payloadNullable, cancellationToken, out _);

    internal PooledAsyncStreamDispatcher<T>.Reader CreateGeneratedInboundReader<T>(
        long requestId, ushort streamId, IRpcCodec<T> codec, bool payloadNullable, CancellationToken cancellationToken)
    {
        var buffer = RegisterGeneratedInboundStream(requestId, streamId, codec, payloadNullable, cancellationToken,
            out var generation);
        return new PooledAsyncStreamDispatcher<T>.Reader(buffer, generation);
    }

    private PooledAsyncStreamDispatcher<T> RegisterGeneratedInboundStream<T>(
        long requestId, ushort streamId, IRpcCodec<T> codec, bool payloadNullable, CancellationToken cancellationToken,
        out long generation)
    {
        ArgumentNullException.ThrowIfNull(codec);
        var dispatcher = PooledAsyncStreamDispatcher<T>.Rent(
            cancellationToken,
            codec,
            payloadNullable);
        // Replay may synchronously abandon this stream. Keep its generation
        // pinned through registration and any failure cleanup.
        generation = dispatcher.RetainForRegistration();
        try
        {
            StreamManager.Register(requestId, streamId, dispatcher);
            if (dispatcher.CapturePhysicalLeaseGeneration() != generation)
                throw new OperationCanceledException("The inbound stream closed during registration.");
            return dispatcher;
        }
        catch (Exception registrationException)
        {
            dispatcher.Complete(registrationException);
            SharpLinkAsyncCleanup.DisposeSynchronously(dispatcher);
            throw;
        }
        finally { dispatcher.ReleaseRegistrationRetention(generation); }
    }

    // The bridge consumes this receipt once; physical tails retain their own work and CTS.
    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask PumpGeneratedOutboundStreamAsync<T>(
        long requestId,
        ushort streamId,
        IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec,
        bool payloadNullable,
        CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(codec);

        var deadline = callContext?.LocalRpcDeadline ?? default;
        var deadlineTimeProvider = callContext?.DeadlineTimeProvider;
        var lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hasPhysicalTail = false;
        var deferDisposal = false;
        var deadlineWon = false;
        IAsyncEnumerator<T>? enumerator = null;
        GeneratedMoveDeadlineScope? moveDeadline = null;
        SharpLinkTimer.GeneratedSendDeadlineScope sendDeadline = default;
        try
        {
            enumerator = stream.GetAsyncEnumerator(lifetimeCancellation.Token);
            try
            {
                var exactSizeCodec = codec as IRpcSizedCodec<T>;
                if (exactSizeCodec is not null && !exactSizeCodec.CanExactSize)
                    exactSizeCodec = null;
                var outputRegistration = exactSizeCodec is not null && SizedOutputCreditSlotEligibility<T>.Enabled &&
                    IsPlainTcp && CompressionProfile is null && !codec.GetType().IsCollectible
                    ? stream as IGeneratedOutputCreditRegistration
                    : null;

                while (true)
                {
                    var moveNext = enumerator.MoveNextAsync();
                    bool hasNext;
                    if (!deadline.HasValue || deadlineTimeProvider is null || moveNext.IsCompletedSuccessfully)
                    {
                        hasNext = await moveNext.ConfigureAwait(false);
                    }
                    else
                    {
                        var moveNextTask = moveNext.AsTask();
                        try
                        {
                            moveDeadline ??= new GeneratedMoveDeadlineScope(
                                deadline, deadlineTimeProvider, lifetimeCancellation.Token);
                            await moveDeadline.WaitForReadyAsync(moveNextTask).ConfigureAwait(false);
                            if (!moveDeadline.Claim(moveNextTask))
                            {
                                deadlineWon = true;
                                TryCancelGeneratedLifetime(lifetimeCancellation);
                                stream = RetainGeneratedPhysicalWork(stream, moveNextTask);
                                hasPhysicalTail = true;
                                throw CreateGeneratedStreamDeadlineExceededException();
                            }
                        }
                        catch when (!hasPhysicalTail && !moveNextTask.IsCompleted)
                        {
                            stream = RetainGeneratedPhysicalWork(stream, moveNextTask);
                            hasPhysicalTail = true;
                            throw;
                        }
                        hasNext = await moveNextTask.ConfigureAwait(false);
                    }

                    if (!hasNext)
                        break;

                    var item = enumerator.Current;
                    if (!payloadNullable && default(T) is null && item is null)
                    {
                        throw new SharpLinkException(
                            SharpLinkErrorCode.Internal,
                            "A non-nullable RPC stream response was null.");
                    }

                    var send = SendGeneratedStreamChunkAsync(
                        requestId, streamId, item, codec, exactSizeCodec,
                        deadline, deadlineTimeProvider, lifetimeCancellation.Token, outputRegistration);
                    if (!deadline.HasValue || deadlineTimeProvider is null || send.IsCompletedSuccessfully)
                    {
                        await send.ConfigureAwait(false);
                    }
                    else
                    {
                        var lifetimeToken = lifetimeCancellation.Token;
                        var systemClock = ReferenceEquals(deadlineTimeProvider, TimeProvider.System);
                        // The unsized helper is non-generic; sized receipts are
                        // source-backed only when their state machine is noncollectible.
                        var sendTask = systemClock && !send.IsCompleted &&
                            (exactSizeCodec is null || !typeof(T).IsCollectible)
                            ? null
                            : send.AsTask();
                        try
                        {
                            bool completed;
                            if (systemClock)
                            {
                                try
                                {
                                    completed = sendTask is null
                                        ? sendDeadline.TryStartWait(send, deadline, lifetimeToken, out var readiness)
                                        : sendDeadline.TryStartWait(sendTask, deadline, lifetimeToken, out readiness);
                                    if (completed)
                                    {
                                        await readiness.ConfigureAwait(false);
                                        completed = sendDeadline.Claim(sendTask, deadline, lifetimeToken);
                                    }
                                }
                                finally { sendDeadline.EndWait(); }
                            }
                            else
                            {
                                completed = await SharpLinkTimer.WaitForCustomGeneratedSendAsync(
                                    sendTask!, deadline, deadlineTimeProvider,
                                    lifetimeToken).ConfigureAwait(false);
                            }

                            if (!completed)
                            {
                                deadlineWon = true;
                                TryCancelGeneratedLifetime(lifetimeCancellation);
                                var work = sendTask ?? sendDeadline.RetainPendingSource() ?? Task.CompletedTask;
                                stream = RetainGeneratedPhysicalWork(stream, work);
                                hasPhysicalTail = true;
                                throw CreateGeneratedStreamDeadlineExceededException();
                            }
                        }
                        catch when (!hasPhysicalTail)
                        {
                            var work = sendTask is null
                                ? sendDeadline.RetainPendingSource()
                                : sendTask.IsCompleted ? null : sendTask;
                            if (work is not null)
                            {
                                stream = RetainGeneratedPhysicalWork(stream, work);
                                hasPhysicalTail = true;
                            }
                            else
                            {
                                // A Task-backed send can fault after cancellation was selected.
                                // The direct callback observes its source itself.
                                _ = sendTask?.Exception;
                            }
                            throw;
                        }
                    }
                }

                ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider, ref deadlineWon);
                SendGeneratedStreamComplete(requestId, streamId, deadline, deadlineTimeProvider, ref deadlineWon);
            }
            finally
            {
                try
                {
                    // No logical wait remains. Detach our control registration before
                    // canceling the lifetime; the enumerator's own observers still run.
                    sendDeadline.Dispose();
                    moveDeadline?.Dispose();
                }
                finally
                {
                    TryCancelGeneratedLifetime(lifetimeCancellation);
                    if (hasPhysicalTail || deadlineWon)
                    {
                        // Compiler iterators reject DisposeAsync during an in-flight MoveNext.
                        // The cold owner invokes it once, only after the prior work really exits.
                        // Even EOF can select the deadline with no pending work: hand off before
                        // entering a potentially blocking synchronous DisposeAsync prefix.
                        if (!hasPhysicalTail)
                        {
                            stream = RetainGeneratedPhysicalWork(stream, Task.CompletedTask);
                            hasPhysicalTail = true;
                        }
                        deferDisposal = true;
                    }
                    else
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                moveDeadline?.Dispose();
            }
            finally
            {
                if (hasPhysicalTail)
                    ((IGeneratedOutputPhysicalLifetime)stream).GetPhysicalTail().Seal(
                        lifetimeCancellation, deferDisposal ? enumerator : null);
                else
                    lifetimeCancellation.Dispose();
            }
        }
    }

    private static IAsyncEnumerable<T> RetainGeneratedPhysicalWork<T>(IAsyncEnumerable<T> stream, Task work)
    {
        if (stream is not IGeneratedOutputPhysicalLifetime)
            stream = new GeneratedOutputPhysicalLifetimeStream<T>(stream);
        ((IGeneratedOutputPhysicalLifetime)stream).GetPhysicalTail().Add(work);
        return stream;
    }

    private static void TryCancelGeneratedLifetime(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch
        {
            // Cancellation is cleanup after the call has already selected its terminal path.
            // User callbacks cannot replace that terminal outcome.
        }
    }

    private void SendGeneratedStreamComplete(
        long requestId,
        ushort streamId,
        RpcDeadline deadline,
        TimeProvider? deadlineTimeProvider,
        ref bool deadlineWon)
    {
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

            // The enqueue is the publication commit. Re-check after frame construction so clean
            // EOF cannot publish after the frozen RPC deadline merely because the pump checked
            // before building the terminal frame.
            ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider, ref deadlineWon);
            ownsWriter = false;
            try
            {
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

    private static void ThrowIfGeneratedStreamDeadlineExpired(
        RpcDeadline deadline,
        TimeProvider? timeProvider,
        ref bool deadlineWon)
    {
        if (timeProvider is not null && deadline.IsExpired(timeProvider))
        {
            deadlineWon = true;
            throw CreateGeneratedStreamDeadlineExceededException();
        }
    }

    private static void ThrowIfGeneratedStreamDeadlineExpired(
        RpcDeadline deadline,
        TimeProvider? timeProvider)
    {
        if (timeProvider is not null && deadline.IsExpired(timeProvider))
            throw CreateGeneratedStreamDeadlineExceededException();
    }

    private static SharpLinkException CreateGeneratedStreamDeadlineExceededException()
        => new(
            SharpLinkErrorCode.DeadlineExceeded,
            "RPC deadline exceeded during server stream production.");

    // Keep the generated-server path concrete and codec-bound. Exact-size codecs retain the
    // credit-before-serialize path; only the universal unsized fallback enters the session-owned
    // pre-credit serialized-memory admission helper.
    private ValueTask SendGeneratedStreamChunkAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcCodec<T> codec,
        IRpcSizedCodec<T>? exactSizeCodec,
        RpcDeadline deadline,
        TimeProvider? deadlineTimeProvider,
        CancellationToken cancellationToken,
        IGeneratedOutputCreditRegistration? outputRegistration)
    {
        if (exactSizeCodec is not null &&
            exactSizeCodec.TryGetEncodedSize(item, out var knownEncodedBytes, out var sizedSnapshot))
        {
            return SendStreamChunkKnownSizeAsync(
                requestId,
                streamId,
                item,
                exactSizeCodec,
                knownEncodedBytes,
                sizedSnapshot,
                cancellationToken,
                deadline,
                deadlineTimeProvider,
                outputRegistration);
        }

        return SendUnsizedStreamChunkAsync(
            requestId,
            streamId,
            item,
            codec,
            cancellationToken,
            deadline,
            deadlineTimeProvider);
    }

    private static class SizedOutputCreditSlotEligibility<T>
    {
        internal static readonly bool Enabled = typeof(T).IsValueType && !typeof(T).IsCollectible &&
            !typeof(RpcSession).Assembly.IsCollectible;
    }

    internal ValueTask SendStreamChunkKnownSizeAsync<T>(
        long requestId,
        ushort streamId,
        T item,
        IRpcSizedCodec<T> sizedCodec,
        int encodedBytes,
        IRpcSizedCodecSnapshot? sizedSnapshot,
        CancellationToken cancellationToken,
        RpcDeadline deadline = default,
        TimeProvider? deadlineTimeProvider = null,
        IGeneratedOutputCreditRegistration? outputRegistration = null)
    {
        var creditBytes = Math.Max(1, encodedBytes);
        ValueTask credit;
        try
        {
            var controller = Volatile.Read(ref _protocolState).FlowController;
            credit = controller is null
                ? ValueTask.CompletedTask
                : controller.AcquireSendCreditAsync(requestId, streamId, creditBytes, cancellationToken,
                    allowSizedCreditSlot: false, outputRegistration);
        }
        catch (Exception failure)
        {
            credit = ValueTask.FromException(failure);
        }

        // The ordinary async builder still isolates user codec changes to the
        // execution context. Only genuinely pending credit needs the pooled frame.
        return credit.IsCompleted
            ? SendSizedAfterCompletedCreditAsync(credit, requestId, streamId, item, sizedCodec,
                encodedBytes, creditBytes, sizedSnapshot, deadline, deadlineTimeProvider)
            : SendSizedAfterPendingCreditAsync(credit, requestId, streamId, item, sizedCodec,
                encodedBytes, creditBytes, sizedSnapshot, deadline, deadlineTimeProvider);
    }

    private async ValueTask SendSizedAfterCompletedCreditAsync<T>(
        ValueTask credit, long requestId, ushort streamId, T item, IRpcSizedCodec<T> codec,
        int encodedBytes, int creditBytes, IRpcSizedCodecSnapshot? snapshot, RpcDeadline deadline,
        TimeProvider? timeProvider)
    {
        try { await credit.ConfigureAwait(false); }
        catch
        {
            ReleaseFailedSizedSnapshot(codec, snapshot);
            throw;
        }
        SendSizedWithCredit(requestId, streamId, item, codec, encodedBytes, creditBytes, snapshot, deadline, timeProvider);
    }

    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SendSizedAfterPendingCreditAsync<T>(
        ValueTask credit, long requestId, ushort streamId, T item, IRpcSizedCodec<T> codec,
        int encodedBytes, int creditBytes, IRpcSizedCodecSnapshot? snapshot, RpcDeadline deadline,
        TimeProvider? timeProvider)
    {
        try { await credit.ConfigureAwait(false); }
        catch
        {
            ReleaseFailedSizedSnapshot(codec, snapshot);
            throw;
        }
        SendSizedWithCredit(requestId, streamId, item, codec, encodedBytes, creditBytes, snapshot, deadline, timeProvider);
    }

    private void SendSizedWithCredit<T>(
        long requestId, ushort streamId, T item, IRpcSizedCodec<T> sizedCodec, int encodedBytes,
        int creditBytes, IRpcSizedCodecSnapshot? sizedSnapshot, RpcDeadline deadline, TimeProvider? deadlineTimeProvider)
    {
        IRpcByteBufferWriter? writer = null;
        var ownsWriter = true;
        try
        {
            writer = RentSizedStreamItemFrameWriter(encodedBytes);
            using (writer.BeginPacketScope(
                       ProtocolV2FrameType.StreamData,
                       ProtocolV2FrameFlags.None,
                       unchecked((ulong)requestId)))
            {
                writer.GetSpan(sizeof(ushort) + encodedBytes + 4);
                writer.Advance(0);
                var idSpan = writer.GetSpan(sizeof(ushort));
                BinaryPrimitives.WriteUInt16LittleEndian(idSpan, streamId);
                writer.Advance(sizeof(ushort));
                sizedCodec.SerializeSized(item, writer, encodedBytes, sizedSnapshot);
                if (sizedSnapshot is not null)
                {
                    var snapshotToRelease = sizedSnapshot;
                    sizedSnapshot = null;
                    sizedCodec.ReleaseSnapshot(snapshotToRelease);
                }
            }

            var actualEncodedBytes = writer.WrittenCount - ProtocolV3Constants.HeaderBytes - sizeof(ushort);
            if (actualEncodedBytes != encodedBytes)
            {
                throw new InvalidOperationException(
                    "Generated stream item size differed after credit was acquired.");
            }

            ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider);
            ownsWriter = false;
            SendPacket(writer);
        }
        catch
        {
            try { ReturnUnsentStreamCredit(requestId, streamId, creditBytes); }
            finally { ReleaseFailedSizedSnapshot(sizedCodec, sizedSnapshot); }
            throw;
        }
        finally
        {
            if (ownsWriter && writer is not null)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    private static void ReleaseFailedSizedSnapshot<T>(IRpcSizedCodec<T> codec, IRpcSizedCodecSnapshot? snapshot)
    {
        if (snapshot is null)
            return;
        try { codec.ReleaseSnapshot(snapshot); }
        catch { /* Preserve the primary failure, as in the combined send path. */ }
    }
}

/// <summary>
/// Exposes only generated stream protocol operations. Business exception policy belongs to the
/// Server invocation bridge that composes this adapter.
/// </summary>
internal sealed class RpcSessionGeneratedServerBridge(RpcSession session) : IRpcGeneratedServerBridge
{
    public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
    {
        if (callContext is { } context &&
            context.DeadlineTimeProvider is { } timeProvider &&
            context.LocalRpcDeadline.IsExpired(timeProvider))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded.");
        }
    }

    public IAsyncEnumerable<T> CreateInboundStream<T>(
        long requestId,
        ushort streamId,
        IRpcCodec<T> codec,
        bool payloadNullable,
        CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
        => session.CreateGeneratedInboundStream(
            requestId,
            streamId,
            codec,
            payloadNullable,
            cancellationToken);

    public ValueTask PumpOutboundStreamAsync<T>(
        long requestId,
        ushort streamId,
        IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
        => session.PumpGeneratedOutboundStreamAsync(
            requestId,
            streamId,
            stream,
            codec,
            method.ResponseNullable,
            cancellationToken, callContext);
}
