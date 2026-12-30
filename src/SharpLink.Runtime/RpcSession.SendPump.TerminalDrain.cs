namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private void CompleteFrameQueues(Exception? exception = null)
        {
            _progressQueue.Writer.TryComplete(exception);
            _normalQueue.Writer.TryComplete(exception);
            Volatile.Read(ref _responseQueue)?.Writer.TryComplete(exception);
            Volatile.Read(ref _bulkQueue)?.Writer.TryComplete(exception);
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;
            CompleteFrameQueues();
            PulseCapacityWaiters();
            _wakeup.Signal();
        }

        private bool PublishFaultAndSeal(SharpLinkException exception)
        {
            var published = _session.TryPublishFault(exception, SessionTerminalState.QuiescentPumpFault);
            Interlocked.Exchange(ref _stopped, 1);
            CompleteFrameQueues(exception);
            return published;
        }

        private bool ReportFaultOnce(SharpLinkException exception, bool alreadyPublished = false)
        {
            if (Interlocked.Exchange(ref _faulted, 1) != 0)
                return false;

            // Every output await has finished. Publish the cause before stop can
            // reject a producer, but release capacity waiters before cancellation
            // or disconnect callbacks can synchronously join their cleanup.
            var published = alreadyPublished || PublishFaultAndSeal(exception);
            PulseCapacityWaiters();
            _wakeup.Signal();
            if (published)
                _session.CompleteFault(exception);
            return published;
        }

        private static SharpLinkException NormalizeTransportException(Exception exception)
            => exception as SharpLinkException ??
               new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Transport output failed.", exception);

        private static SharpLinkException CreateTransportClosedException()
            => new(SharpLinkErrorCode.ConnectionClosed, "Transport output completed.");

        private void DrainTerminalFrames(List<OwnedFrame> pending, Exception terminalException)
        {
            List<Exception>? failures = null;
            for (var index = 0; index < pending.Count; index++)
            {
                var frame = pending[index];
                pending[index] = default;
                CompleteTerminalFrame(frame, terminalException, ref failures);
            }
            pending.Clear();
            try { DrainQueuedFrames(terminalException); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
            finally { _requestBytesBeforeBulk = 0; }
            PulseCapacityWaiters();
            ThrowTerminalFrameFailures(failures);
        }

        // Queues are sealed. A scheduling yield here would look like the
        // end of the drain and strand later replies and flush completions.
        private readonly struct TerminalReplies : IReplyPolicy
        {
            public bool TryRead(SendPump pump, ChannelReader<OwnedFrame> reader, bool hasBulk, bool fence,
                out OwnedFrame frame, out bool deferred)
            {
                deferred = false;
                return reader.TryRead(out frame);
            }
        }

        private void DrainQueuedFrames(Exception terminalException)
        {
            List<Exception>? failures = null;
            while (_progressQueue.Reader.TryRead(out var frame))
                CompleteTerminalFrame(frame, terminalException, ref failures);
            var replies = default(TerminalReplies);
            while (TryReadApplicationFrame(ref replies, out var frame))
                CompleteTerminalFrame(frame, terminalException, ref failures);
            ThrowTerminalFrameFailures(failures);
        }

        private static void ThrowTerminalFrameFailures(List<Exception>? failures)
        {
            // A pending-call observer is part of this joined pump lifetime. Its failure must
            // remain visible, but must not retain the next frame, either queue or flush marker.
            if (failures is { Count: 1 })
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures is not null)
                throw new AggregateException(failures);
        }

        private void CompleteTerminalFrame(OwnedFrame frame, Exception terminalException, ref List<Exception>? failures)
        {
            try
            {
                CompleteReserved(frame, terminalException, completeFlushWaiter: true);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }
    }
}
