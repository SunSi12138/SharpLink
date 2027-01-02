using System.IO;

namespace SharpLink;

public sealed partial class PeerSession
{
    private async Task ExchangeRequiredAsync(bool dialer, Type[]? required, SharpLinkNode.HandshakeAdmission admission,
        CancellationToken token)
    {
        if (!CanInvoke && required is { Length: > 0 })
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "The peer disabled a required direction.");
        var exchange = new RequiredExchange(this, admission, token);
        // Keep the dialer's first turn. Once the listener has answered a Bind it
        // can begin its own requests without waiting for the dialer's Ready.
        if (!dialer) await exchange.AcceptAsync(untilFirstBind: required is { Length: > 0 }).ConfigureAwait(false);
        await CheckPeerInventoryAsync(exchange).ConfigureAwait(false);
        foreach (var type in required ?? [])
        {
            var (contract, _) = _node.ResolveContract(type);
            var view = new ContractView(contract.ContractId, default, contract.Methods);
            var request = new PeerFrame(PeerOp.Bind, _origin, ++_transaction, view.Encode());
            if (request.Body.Length > _maxPayload) throw PeerFrame.Protocol();
            var reply = await exchange.RequestAsync(request).ConfigureAwait(false);
            if (reply.Kind != PeerOp.BindAck || reply.Id != request.Id || reply.Origin != _origin)
                throw PeerFrame.Protocol();
            var routes = new BoundRoutes(this, []);
            ReadBinding(view, PeerFrame.ReadResult(reply.Body, out _).ToArray(), routes);
            routes.RequireAll(view);
            _prepared.Add((view.Id, Convert.ToBase64String(request.Body)), (routes, Task.FromResult(routes)));
        }
        // The listener still sends Ready last. Check every provisional grant
        // again after receiving all remote requests, and again at publication.
        if (!dialer) await exchange.AcceptAsync().ConfigureAwait(false);
        _node.CheckReady(this, token, publishing: false);
        await exchange.AcceptAsync(new PeerFrame(PeerOp.Control, _origin, 0, Envelope(3, []))).ConfigureAwait(false);
    }

    // After rejecting a request there is no further protocol work. The
    // opposite reader may itself be blocked on flushing its last reply.
    private async ValueTask RejectHandshakeAsync(PeerFrame response, SharpLinkNode.HandshakeAdmission admission,
        CancellationToken token)
    {
        try
        {
            var send = response.FlushAsync(_transport.Output, token, admission);
            if (send.IsCompleted)
            {
                await send.ConfigureAwait(false);
                return;
            }
            var writing = send.AsTask();
            // Drain at most one crossed frame. Do not dispatch it or wait for
            // the remote endpoint to send anything once our reply is flushed.
            var reading = PeerFrame.ReadAsync(_transport.Input, _maxPayload, token).AsTask();
            if (await Task.WhenAny(writing, reading).ConfigureAwait(false) == writing && !reading.IsCompleted)
                _transport.Input.CancelPendingRead();
            try { await reading.ConfigureAwait(false); }
            catch (Exception) { /* The handshake has already failed. */ }
            await writing.ConfigureAwait(false);
        }
        catch (IOException) when (!token.IsCancellationRequested)
        {
            // Concurrent rejection can close the pipe as our flush completes.
            // Keep the original local rejection, even if delivery failed.
        }
    }

    // One reader and at most one request per direction. Neither the binding
    // transaction numbers nor the recovery receipts are globally unique.
    private sealed class RequiredExchange(PeerSession peer, SharpLinkNode.HandshakeAdmission admission, CancellationToken token)
    {
        private long _lastBind;
        private bool _ready;

        internal async ValueTask<PeerFrame> RequestAsync(PeerFrame request)
        {
            PeerFrame? outgoing = request;
            while (true)
            {
                var frame = await NextAsync(outgoing).ConfigureAwait(false);
                if (frame.Origin == peer._origin) return frame;
                outgoing = await AnswerAsync(frame).ConfigureAwait(false);
            }
        }

        internal async ValueTask AcceptAsync(PeerFrame? outgoing = null, bool untilFirstBind = false)
        {
            while (!_ready && (!untilFirstBind || _lastBind == 0))
            {
                var frame = await NextAsync(outgoing).ConfigureAwait(false);
                outgoing = await AnswerAsync(frame).ConfigureAwait(false);
            }
            if (outgoing is { } last) await last.FlushAsync(peer._transport.Output, token, admission).ConfigureAwait(false);
        }

        private async ValueTask<PeerFrame?> AnswerAsync(PeerFrame frame)
        {
            if (_ready || frame.Origin != peer.Remote) throw PeerFrame.Protocol();
            if (frame is { Kind: PeerOp.Control, Id: 0 } && frame.Body is [3, 0, 0, 0, 0, 0])
            {
                _ready = true;
                return null;
            }
            if (_lastBind == 0 && frame is { Kind: PeerOp.Control, Id: 0 } && frame.Body is [13, 0, ..])
                return await peer.ConfirmInventoryAsync(frame, admission, token).ConfigureAwait(false);
            if (frame.Kind != PeerOp.Bind || frame.Id <= _lastBind) throw PeerFrame.Protocol();
            _lastBind = frame.Id;
            var reply = peer.CreateBindingResponse(frame, negotiating: true);
            if (reply.Body.Length > peer._maxPayload) throw PeerFrame.Protocol();
            try { PeerFrame.ReadResult(reply.Body, out _); }
            catch (SharpLinkException)
            {
                admission.Reject();
                await peer.RejectHandshakeAsync(reply, admission, token).ConfigureAwait(false);
                throw;
            }
            return reply;
        }

        private async ValueTask<PeerFrame> NextAsync(PeerFrame? outgoing)
        {
            var write = outgoing is { } frame ? frame.FlushAsync(peer._transport.Output, token, admission) : default;
            PeerFrame next;
            if (write.IsCompleted)
            {
                await write.ConfigureAwait(false);
                next = await PeerFrame.ReadAsync(peer._transport.Input, peer._maxPayload, token).ConfigureAwait(false);
            }
            else
            {
                // Large simultaneous requests (or replies) can both exceed a
                // transport's pause threshold. Drain the input during the flush.
                var send = write.AsTask();
                var read = PeerFrame.ReadAsync(peer._transport.Input, peer._maxPayload, token).AsTask();
                var first = await Task.WhenAny(send, read).ConfigureAwait(false);
                if (!first.IsCompletedSuccessfully)
                {
                    // The handshake is decided. Cancelling and joining the other
                    // operation still needs the connection, but no handshake permit.
                    admission.Reject();
                    if (first == send) peer._transport.Input.CancelPendingRead();
                    else peer._transport.Output.CancelPendingFlush();
                    try { await (first == send ? read : send).ConfigureAwait(false); }
                    catch (Exception) { /* Report the first transport failure. */ }
                    await first.ConfigureAwait(false);
                }
                await send.ConfigureAwait(false);
                next = await read.ConfigureAwait(false);
            }
            CheckRejection(next);
            return next;
        }
    }
}
