using Microsoft.Extensions.Logging;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // This window exists only for one unpublished dial. Its single writer
    // allocates IDs in send order. Only the handshake reader consumes them.
    internal sealed class BootstrapBindWindow(RpcSession session, ReadOnlyMemory<HandshakeBinding> items)
    {
        internal const int MaxCount = 8;
        internal const int MaxBytesPerDirection = 2048;
        private ulong _first;
        private int _received;

        internal async Task RunAsync(Func<RpcSession, CancellationToken, BootstrapBindWindow?, Task> read,
            CancellationToken cancellationToken, ILogger logger)
        {
            using var timer = new ContractBindingTimer(session.RuntimeContext.TimeProvider, logger);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(
                session.LifetimeToken, timer.Token, cancellationToken);
            var ct = budget.Token;
            lock (session._preparedBindingGate)
            {
                ct.ThrowIfCancellationRequested();
                CheckBootstrap();
                if (_first != 0 || items.Length is < 2 or > MaxCount ||
                    session._pendingContractBind is not null || session._preparedBindingReleasePending)
                    throw InvalidContractBindingFrame("A bootstrap Bind window requires exclusive binding control.");
                _first = checked(session._lastContractBindOperation + 1);
                // Reserve the same exclusive lane used by Release and promotion.
                session._preparedBindingReleasePending = true;
            }

            // Do not wait for the entire window to flush before reading.
            // Either half can encounter backpressure or fail independently.
            var sending = SendAsync(budget);
            try
            {
                for (var i = 0; i < items.Length; i++)
                {
                    await read(session, ct, this).ConfigureAwait(false);
                    if (_received != i + 1)
                        throw InvalidContractBindingFrame("Missing ordered bootstrap Bind receipt.");
                }
                await sending.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception error)
            {
                await budget.CancelAsync().ConfigureAwait(false);
                await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (error is OperationCanceledException && sending.IsFaulted)
                    await sending.ConfigureAwait(false);
                throw;
            }
            finally
            {
                lock (session._preparedBindingGate)
                {
                    session._preparedBindingReleasePending = false;
                    session.SignalBindingControlSettled();
                }
            }
        }

        private async Task SendAsync(CancellationTokenSource budget)
        {
            try
            {
                for (var i = 0; i < items.Length; i++)
                {
                    var item = items.Span[i];
                    ulong operation;
                    lock (session._preparedBindingGate)
                    {
                        budget.Token.ThrowIfCancellationRequested();
                        CheckBootstrap();
                        if (session._versionSourceFrozen || session._versionCandidate?.Contract == item.Bind.Contract)
                            throw BindingControlUnavailable();
                        operation = checked(++session._lastContractBindOperation);
                    }
                    await session.SendContractBindAsync(operation, item.Bind with { Methods = item.Methods },
                        budget.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                await budget.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal void Receive(ulong operation, ReadOnlySequence<byte> payload, CancellationToken ct)
        {
            if (_received >= items.Length || operation != _first + (ulong)_received)
                throw InvalidContractBindingFrame("Out-of-order bootstrap Bind acknowledgement.");
            var item = items.Span[_received];
            var ack = ContractBindingWire.ReadAck(ref payload, item.Methods.Length);
            if (!payload.IsEmpty)
                throw InvalidContractBindingFrame("Unexpected trailing bytes after bootstrap BindAck.");
            lock (session._preparedBindingGate)
            {
                ct.ThrowIfCancellationRequested();
                CheckBootstrap();
                if (!session._preparedBindingReleasePending || operation > session._lastContractBindOperation ||
                    (session._versionSessionAuthority != default && session._versionSessionAuthority != ack.Authority))
                    throw InvalidContractBindingFrame("Unexpected bootstrap Bind operation or session authority.");
                item.Verify(ack);
                session._versionSessionAuthority = ack.Authority;
                if (ack.Status == ContractBindStatus.Bound)
                {
                    if (session.AcceptBindingIncarnationLocked(ack.BindingId))
                        session._preparedBindings.Add(ack.Contract, new PreparedContractRoute(session, ack) { FromHandshake = true });
                    else if (item.Required)
                        throw item.RequiredFailure(ContractBindStatus.Superseded);
                }
                _received++;
            }
        }

        private void CheckBootstrap()
        {
            session.EnsureLocalBindingControlReady();
            if (!session.SupportsBootstrapBindWindow ||
                (session.NegotiatedCapabilities & ProtocolV2Capabilities.BootstrapBindWindow) == 0 ||
                Volatile.Read(ref session._telemetryConnectionState) != TelemetryNotOpened)
                throw InvalidContractBindingFrame("A Bind window requires an unpublished negotiated session.");
        }
    }
}
