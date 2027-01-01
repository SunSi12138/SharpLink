namespace SharpLink;

public sealed partial class PeerSession
{
    private sealed partial class PeerCall
    {
        private bool _dispatching;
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
                if (TimedOut) ExpireInbound();
            }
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

        // The output producer and the deadline observer serialize only the
        // handoff to the writer. Never hold this lock across MoveNext, a
        // codec, a flush or disposal. Uploads have independent producers.
        private Task SendStreamFrame(PeerFrame frame)
        {
            if (_outgoing) return _session._writer.Send(frame);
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
                _session._writer.SendItem(frame, pending ??= new());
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

        internal Task Reply(SharpLinkCallContextSnapshot context, Exception? failure, bool admission = false,
            ReadOnlyMemory<byte> body = default, PeerPayload? owner = null)
        {
            PeerFrame response = default;
            if (failure == null && !Token.IsCancellationRequested && _method.Kind != RpcMethodKind.OneWay)
            {
                try
                {
                    var sealedMetadata = _metadata?.Seal();
                    var encoded = _session.EncodeBusiness(body, true, _policy, Token);
                    response = new(PeerOp.Response, _origin, _id, PeerFrame.Result(null, encoded, sealedMetadata), owner);
                }
                catch (Exception error) { failure = error; }
            }

            bool expired = TimedOut || context.LocalRpcDeadline.IsExpired(_session._node.Clock);
            lock (_gate)
            {
                if (TimedOut || expired && !Token.IsCancellationRequested) ExpireInbound();
                if (_deadlineReply != null) return _deadlineReply;
                _finished = true;
                if (Token.IsCancellationRequested || _session._closed.IsCancellationRequested)
                {
                    _sample = null;
                    failure ??= new OperationCanceledException(Token);
                }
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
                    return _sample == null && _trace == null
                        ? _session._writer.Send(response)
                        : _session._writer.SendReply(response, ReportSuccess);
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
                {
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
