namespace SharpLink;

public sealed partial class PeerSession
{
    private sealed partial class PeerCall
    {
        private bool _dispatching;
        private bool? _earlyDisconnect;
        private Task? _deadlineReply;
        private PeerReplyMetadata? _metadata;
        private NodeTelemetry.Scope? _trace;
        private RolloutWindow? _sample;
        private PeerWriter.ItemWindow? _outputWindow;
        private Task? _outputFlush;

        internal void BeginInbound(NodeTelemetry.Scope? trace, RpcServiceCall<object>? lease)
        {
            lock (_gate)
            {
                _trace = trace;
                _sample = lease?.DetachHealth();
                _dispatching = true;
                // A short budget may expire before admission returns. No user
                // code can run before attaching the sample and trace here.
                if (_earlyDisconnect is { } disconnected)
                {
                    trace?.CancelInbound(disconnected);
                    _trace = null;
                }
                else if (TimedOut) ExpireInbound();
                else if (Token.IsCancellationRequested) CancelInboundTrace();
            }
        }

        // Called under _gate, before Reply or ExpireInbound owns completion.
        // The handler may ignore cancellation. Its lease and physical response
        // still belong to dispatch until the handler actually returns.
        private void CancelInboundTrace()
        {
            if (_finished) return;
            // A Cancel can precede EOF while admission or activity creation
            // is still pending. Preserve its cause until the scope attaches.
            if (!_dispatching)
            {
                _earlyDisconnect ??= _session._closed.IsCancellationRequested;
                return;
            }
            _trace?.CancelInbound(_session._closed.IsCancellationRequested);
            _trace = null;
        }

        internal RpcGeneratedEntryDeadline CreateEntry(in RpcDeadline deadline, SharpLinkMetadata? metadata,
            in RpcGeneratedPreparedMethod method)
        {
            // Even a handler without a context parameter may have typed
            // interceptors. Both paths carry the original admission deadline.
            var clock = _session._node.Clock;
            var scoped = deadline with { Origin = _session._inbound!.Origin };
            var entry = _method.Kind == RpcMethodKind.Unary && method.CanOmitCallContext
                ? new RpcGeneratedEntryDeadline(new SharpLinkCallContextValue(
                    _session.SessionId, _session.Authentication, metadata, scoped, clock))
                : new RpcGeneratedEntryDeadline(new SharpLinkCallContextSnapshot(
                    _session.SessionId, _session.Authentication, scoped, clock, metadata), default);
            if (!method.UsesCallContextValue || _method.Kind == RpcMethodKind.OneWay) return entry;
            lock (_gate)
            {
                Token.ThrowIfCancellationRequested();
                _metadata = new PeerReplyMetadata(_id, HasOutput, _session._writer.MaxBodySize(PeerOp.Response));
                return entry.WithResponseWriter(_metadata, _id);
            }
        }

        // The output producer and the deadline observer serialize only the
        // handoff to the writer. Never hold this lock across MoveNext, a
        // codec, a flush or disposal. Uploads have independent producers.
        private Task SendStreamFrame(PeerFrame frame)
        {
            if (_outgoing) return _session._writer.Send(frame, UploadToken);
            lock (_gate)
            {
                Token.ThrowIfCancellationRequested();
                if (_finished || TimedOut) throw new OperationCanceledException(Token);
                return _outputFlush = _session._writer.Send(frame);
            }
        }

        private void QueueStreamItem(PeerFrame frame, ref PeerWriter.ItemWindow? pending)
        {
            if (_outgoing)
            {
                _session._writer.SendItem(frame, pending ??= new(), UploadToken);
                return;
            }
            lock (_gate)
            {
                Token.ThrowIfCancellationRequested();
                if (_finished || TimedOut) throw new OperationCanceledException(Token);
                pending = _outputWindow ??= new();
                _session._writer.SendItem(frame, pending);
            }
        }

        private Task FinishOutput()
        {
            lock (_gate)
            {
                // Close the producer hold exactly once, even if the producer
                // is still blocked inside the next item of this window.
                if (_outputWindow != null)
                {
                    _outputFlush = _outputWindow.Finish();
                    _outputWindow = null;
                }
                return _outputFlush ?? Task.CompletedTask;
            }
        }

        // Called under _gate. Decide ownership before releasing the producer
        // hold. The normal return path joins this same reply on late exit.
        private void ExpireInbound()
        {
            if (!_dispatching || _finished) return;
            _finished = true;
            // A reader can observe _finished before the linked token's
            // asynchronous callbacks run. Do not strand it on Completion.
            if (_streams != null) CloseReaders(new OperationCanceledException(Token));
            if (_session._closed.IsCancellationRequested) _sample = null;
            _trace?.Failure?.ExpireInbound();
            _deadlineReply = SendTimeoutAsync(FinishOutput(), _metadata?.Close());
        }

        private async Task SendTimeoutAsync(Task prefix, SharpLinkMetadata? metadata)
        {
            // Invalidation can take the node lock and telemetry invokes user
            // listeners. Neither belongs on the timer or under the call lock.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                var failure = Deadline();
                Report(failure);
                await prefix.ConfigureAwait(false);
                if (_method.Kind == RpcMethodKind.OneWay) await StopInputs().ConfigureAwait(false);
                else await SendFailure(failure, metadata).ConfigureAwait(false);
            }
            catch (Exception) { _session.Abort(); }
        }

        private Task StopInputs() => NeedsInputStop
            ? _session._writer.SendControl(new(PeerOp.Cancel, _origin, _id, []))
            : Task.CompletedTask;

        private Task SendFailure(Exception failure, SharpLinkMetadata? metadata)
        {
            if (metadata != null)
            {
                try { return _session._writer.Send(new(PeerOp.Response, _origin, _id, PeerFrame.Result(failure, metadata: metadata))); }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                {
                    // Only a fixed status can wait outside the send budget.
                }
            }
            return _session._writer.SendError(_origin, _id, failure);
        }

        private void ReportSuccess() => Report(null);

        private void Report(Exception? failure)
        {
            var sample = _sample;
            var trace = _trace;
            _sample = null;
            _trace = null;
            // Eligibility was fixed at the terminal, before a late cancel
            // or disconnect could change the selected result.
            if (sample != null) _session._node.RecordHealth(sample, failure != null);
            trace?.Complete(failure);
        }

        internal Task? Reply(InboundDispatch dispatch, in RpcDeadline deadline, Exception? failure, bool admission = false,
            ReadOnlyMemory<byte> body = default, PeerPayload? owner = null)
        {
            PeerFrame response = default;
            if (failure == null && !Token.IsCancellationRequested && _method.Kind != RpcMethodKind.OneWay)
            {
                try
                {
                    _trace?.Failure?.Stage(RpcFailureStage.Encode);
                    var sealedMetadata = _metadata?.Seal();
                    var encoded = _session.EncodeBusiness(body, true, _policy, Token);
                    response = new(PeerOp.Response, _origin, _id, PeerFrame.Result(null, encoded, sealedMetadata), owner);
                }
                catch (Exception error) { failure = error; }
            }

            bool expired = TimedOut || !Token.IsCancellationRequested && deadline.IsExpired(_session._node.Clock);
            lock (_gate)
            {
                if (TimedOut || expired && !Token.IsCancellationRequested) ExpireInbound();
                if (_deadlineReply != null) return _deadlineReply;
                if (Token.IsCancellationRequested || _session._closed.IsCancellationRequested)
                {
                    CancelInboundTrace();
                    _sample = null;
                    // A rate clock can throw after the reader accepted Cancel.
                    // Keep execution failures once admission has succeeded.
                    if (failure == null || admission && _stop.StoppedByOwner && failure is not OperationCanceledException)
                        failure = new OperationCanceledException(Token);
                }
                _finished = true;
            }

            if (_method.Kind == RpcMethodKind.OneWay)
            {
                Report(failure);
                return StopInputs();
            }
            var metadata = _metadata?.Close();
            if (failure == null)
            {
                try
                {
                    if (_sample != null || _trace != null)
                        return _session._writer.SendReply(response, ReportSuccess);
                    dispatch.SendResponse(response);
                    return null;
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                {
                    _trace?.Failure?.Stage(RpcFailureStage.Queue);
                    failure = error;
                }
            }
            Report(failure);
            return admission ? _session._writer.SendError(_origin, _id, failure, admission: true)
                : SendFailure(failure, metadata);
        }

        internal Task? FailInbound(Exception error)
        {
            lock (_gate)
            {
                if (_deadlineReply != null) return _deadlineReply;
                _finished = true;
                _sample = null;
            }
            _metadata?.Close();
            Report(error);
            return null;
        }
    }
}
