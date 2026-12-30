namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private IRpcByteBufferWriter EncodeServerCoordination(VersionCoordinationMessage message)
    {
        var writer = RentFrameWriter();
        try
        {
            using (writer.BeginPacketScope(ContractBindingWire.Coordination, ProtocolV2FrameFlags.None, message.Change.Id))
                ContractBindingWire.WriteCoordination(writer, message);
            return writer;
        }
        catch
        {
            RuntimeContext.Buffers.Return(writer);
            throw;
        }
    }

    // Registration covers only the outgoing frame. Neither a remote vote,
    // local approval nor the inventory read can hold up the GoAway sender.
    private async ValueTask SendServerVersionControlAsync(IRpcByteBufferWriter writer,
        VersionCoordinationMessage? message, CancellationToken ct)
    {
        var type = message.HasValue ? ContractBindingWire.Coordination : ContractBindingWire.InventoryQuery;
        var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = false;
        var transferred = false;
        var admitted = false;
        VersionCoordinationPhase previous = default;
        try
        {
            // Prepare and construct the pump before taking the vote gate. A
            // custom transport or buffer provider can run application code.
            transferred = true;
            writer = PrepareOutboundFrame(writer, ct);
            var pump = GetOrCreatePumpOrReturn(writer);
            var frame = CreateFrameOrReturn(writer, forceFlush: true, flushed);
            transferred = false;
            ct.ThrowIfCancellationRequested();
            if (message is { } vote)
            {
                // Use the receive-side lock order. MarkDraining publishes
                // under the inner gate, so it cannot split activation admission
                // from opening the prepared target.
                lock (_versionCoordinationGate)
                    lock (_preparedBindingGate)
                    {
                        RequireVersionControlReady(RpcSessionRole.Server);
                        if (vote.Phase == VersionCoordinationPhase.Activated && _versionActivationNotSent != vote.Change)
                            throw InvalidContractBindingFrame("Activation does not match the one prepared target.");
                        if (!TryBeginServerControlReply(type))
                            throw VersionControlDraining();
                        registered = true;
                        previous = RecordVersionPhase(vote);
                        if (vote.Phase is VersionCoordinationPhase.Offer or VersionCoordinationPhase.Candidate)
                            _lastVersionExchange!.AnnouncedByServer = true;

                        if (vote.Phase == VersionCoordinationPhase.Activated)
                        {
                            // Only a successful append opens this exact target to
                            // Bind. Never wait for capacity under the vote gate.
                            var result = pump.TryAppend(frame, pending: true);
                            if (result != SendEnqueueResult.Accepted)
                                throw CreateSendEnqueueFailure(result);
                            admitted = transferred = true;
                            _versionActivationNotSent = null;
                            _keepVersionTargetBlocked = false;
                        }
                    }
            }
            else
            {
                if (!TryBeginServerControlReply(type))
                    throw VersionControlDraining();
                registered = true;
                RequireVersionControlReady(RpcSessionRole.Server);
            }

            if (admitted)
            {
                // The activation append deferred callbacks until the vote
                // gate was released. Meter listeners and timers may reenter.
                pump.SignalAfterQueued();
                SharpLinkTelemetry.AddSendQueueBytes(frame.Length);
            }
            else
            {
                transferred = true;
                var result = await pump.EnqueueAsync(frame, ct).ConfigureAwait(false);
                if (result != SendEnqueueResult.Accepted)
                    throw CreateSendEnqueueFailure(result);
                admitted = true;
            }

            await flushed.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OutboundFramePhaseException error) when (error.Phase == RpcSessionProtocolPhase.Draining)
        {
            throw VersionControlDraining();
        }
        finally
        {
            if (registered)
            {
                // Cancelling a caller cannot recall a queued frame. The
                // physical pump still owes exactly one flush or terminal
                // receipt. Keep its ticket until that receipt is settled.
                if (admitted && !flushed.Task.IsCompletedSuccessfully)
                    _ = CompleteAbandonedServerControlAsync(type, flushed.Task);
                else
                    CompleteServerControl(type, admitted ? null : message, previous);
            }
            if (!transferred)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    private async Task CompleteAbandonedServerControlAsync(ProtocolV2FrameType type, Task flushed)
    {
        await flushed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (flushed.IsCompletedSuccessfully)
            CompleteServerControl(type, null, default);
        else
            EndServerControlReply(type);
    }

    private void CompleteServerControl(ProtocolV2FrameType type, VersionCoordinationMessage? rejected,
        VersionCoordinationPhase previous)
    {
        if (type != ContractBindingWire.Coordination)
        {
            EndServerControlReply(type);
            return;
        }
        lock (_versionCoordinationGate)
        {
            if (rejected is { } vote && _lastVersionExchange is { } exchange &&
                exchange.Change == vote.Change && exchange.Phase == vote.Phase)
                exchange.Phase = previous;

            // GoAway may have sealed the gate while this frame was flushing.
            // Hand the existing ticket directly to the refusal, including
            // when the peer's next vote has already arrived during the flush.
            if (!ScheduleServerVersionDeclineLocked(transfer: true))
                EndServerControlReply(type);
        }
    }

    // The caller owns the vote gate. A peer can still be Ready while the
    // listener drains a long OneWay or reverse call before GoAway. Settle
    // only a phase in which this exact peer is waiting for our next frame.
    private bool ScheduleServerVersionDeclineLocked(bool transfer = false)
    {
        if (Role != RpcSessionRole.Server || ProtocolPhase != RpcSessionProtocolPhase.Draining ||
            _lastVersionExchange is not { AnnouncedByServer: true } exchange ||
            (!transfer && HasServerControlReply(ContractBindingWire.Coordination)))
            return false;
        var propose = exchange.Phase == VersionCoordinationPhase.Candidate &&
            exchange.Change.Initiator == WireVersionInitiator.Server;
        if (!propose && exchange.Phase is not (VersionCoordinationPhase.Enrolled or
            VersionCoordinationPhase.Propose or VersionCoordinationPhase.Ready))
            return false;
        if (!transfer && !TryBeginServerControlReply(ContractBindingWire.Coordination))
            return false;
        exchange.Phase = VersionCoordinationPhase.Declined;
        _ = SendServerDrainDeclineAsync(exchange.Change, propose);
        return true;
    }

    // Only the exact, locally encoded refusal (or its required Propose)
    // may pass outbound validation after the phase cut. An active query or
    // coordination write never lends its registration to another packet.
    [ThreadStatic] private static IRpcByteBufferWriter? t_serverDrainReceipt;

    private bool IsDrainingServerControlReply(ProtocolV2FrameType type, IRpcByteBufferWriter packet)
    {
        if (type == ContractBindingWire.InventoryQuery || !HasServerControlReply(type))
            return false;
        if (type != ContractBindingWire.Coordination)
            return true;
        if (!ReferenceEquals(packet, t_serverDrainReceipt))
            return false;
        t_serverDrainReceipt = null;
        return SupportsVersionCoordination;
    }

    private ValueTask SendServerDrainReceiptAsync(IRpcByteBufferWriter packet, CancellationToken ct)
    {
        var previous = t_serverDrainReceipt;
        t_serverDrainReceipt = packet;
        try { return SendPacketAndFlushAsync(packet, ct); }
        finally { t_serverDrainReceipt = previous; }
    }

    private async Task SendServerDrainDeclineAsync(VersionCoordinationChange change, bool propose)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, timer.Token);
            // 4.0 requires Propose after a server-led Candidate. The paired
            // refusal takes the place of Prepare and grants no new route.
            if (propose)
                await SendServerDrainReceiptAsync(EncodeServerCoordination(new(VersionCoordinationPhase.Propose, change)),
                    budget.Token).ConfigureAwait(false);
            await SendServerDrainReceiptAsync(EncodeServerCoordination(new(VersionCoordinationPhase.Declined, change,
                DeclineReason: WireVersionDeclineReason.CandidateChanged)), budget.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (IsConnected)
                NotifyDisconnected(error);
        }
        finally
        {
            EndServerControlReply(ContractBindingWire.Coordination);
        }
    }
}
