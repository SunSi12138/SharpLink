namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        // The logical pump is still the sole reader and refund owner. Each byte
        // budget may have one physical admission/flush outstanding. A blocked
        // normal admission thus cannot hide the response or control reserves.
        private async Task ForwardReverseAsync(ReversePeerTransport reverse, List<OwnedFrame> terminal)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation);
            var control = new ForwardSlot(this, reverse.Physical, lifetime.Token);
            var reply = new ForwardSlot(this, reverse.Physical, lifetime.Token);
            var normal = new ForwardSlot(this, reverse.Physical, lifetime.Token);
            var prefix = default(LanePrefix);
            var stagedCancel = false;
            try
            {
                while (true)
                {
                    _controlsBeforeBulk.Charge(control.Settle());
                    prefix.Charge(reply.Settle());
                    normal.Settle();
                    _sessionCancellation.ThrowIfCancellationRequested();
                    if (IsStopRequested)
                    {
                        // Seal all late publishers before taking the final snapshot.
                        CompleteFrameQueues();
                        if (control.Free && reply.Free && normal.Free && !HasProgressFrames() && !HasNormalFrames())
                            return;
                    }

                    if (control.Free && TryReadReverseControl(normal.Current, out var update, out stagedCancel))
                    {
                        if (update.IsWindowUpdate)
                            Volatile.Write(ref _consumedWindowUpdates, _consumedWindowUpdates + 1);
                        control.Begin(update);
                    }

                    if (reply.Free && Volatile.Read(ref _responseQueue) is { } replies &&
                        replies.Reader.TryRead(out var response))
                        reply.Begin(response);

                    if (normal.Free && TryReadReverseNormal(control.Free, stagedCancel, reply.Free, ref prefix, out var frame))
                        normal.Begin(frame);

                    // New producers and physical receipts signal the same latch.
                    // Never race a second reader or leave a losing wait armed.
                    await _wakeup.WaitForPumpAsync().ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                // Unblock pending admissions if a sibling failed. Already accepted
                // copies remain owned by the physical pump through actual flush.
                Exception? cleanup = null;
                var published = (failure as FlushCleanupException)?.PublishedCause;
                try { lifetime.Cancel(); }
                catch (Exception error) { cleanup = error; }
                foreach (var slot in new[] { control, reply, normal })
                {
                    try { await slot.JoinAsync(terminal).ConfigureAwait(false); }
                    catch (FlushCleanupException error)
                    {
                        published ??= error.PublishedCause;
                        cleanup = CombineCleanupExceptions(cleanup, error.Failure);
                    }
                }
                if (cleanup is not null)
                    throw new FlushCleanupException(CombineCleanupExceptions(failure, cleanup), published);
                throw;
            }
        }

        private bool TryReadReverseControl(OwnedFrame forwarding, out OwnedFrame control, out bool stagedCancel)
        {
            stagedCancel = forwarding.Length == 0 && _staged?.First?.Value.IsOrderedCancel == true;
            if (stagedCancel)
                return TryReadRequest(out control);
            return TryReadProgress(forwarding, out control);
        }

        private bool TryReadReverseNormal(bool controlIdle, bool stagedCancel, bool replyIdle,
            ref LanePrefix prefix, out OwnedFrame frame)
        {
            frame = default;
            if (_staged?.First?.Value.IsOrderedCancel == true)
                return false;
            // Snapshot the bulk head before testing for requests. A newly
            // published first stream item must not pass its own request.
            var bulk = Volatile.Read(ref _bulkQueue);
            OwnedFrame head = default;
            var hasBulk = bulk is not null && bulk.Reader.TryPeek(out head);
            // A staged Cancel belongs to the request prefix even if the
            // control allowance is spent. Wait for its physical receipt
            // before launching another pair or completing the fence.
            if (hasBulk && stagedCancel)
                return false;
            if (hasBulk ? TryReadRequestBeforeBulk(controlIdle, out frame) : TryReadRequest(out frame))
                return true;
            if (!hasBulk)
                return false;
            if (head.Length == 0)
            {
                if (!EarlierControlsCovered(controlIdle))
                    return false;
                // Include the outstanding physical receipt in the snapshot.
                // Only successful settlements count, never slot admissions.
                if (!prefix.Done && (!replyIdle || Volatile.Read(ref _responseQueue)?.Reader.TryPeek(out _) == true))
                {
                    prefix.Start(this);
                    return false;
                }
                prefix = default;
            }
            return TakeBulkHead(bulk!, out frame);
        }

        private sealed class ForwardSlot(SendPump pump, RpcSession physical, CancellationToken cancellation)
        {
            private readonly List<OwnedFrame> _held = new(1);
            private Task? _send;
            internal bool Free => _send is null;
            internal OwnedFrame Current => _held.Count == 0 ? default : _held[0];

            internal void Begin(OwnedFrame frame)
            {
                _held.Add(frame);
                _send = frame.Length == 0
                    ? Task.CompletedTask
                    : physical.ForwardPeerFrameAsync(frame.Memory, cancellation).AsTask();
                if (_send.IsCompleted)
                    pump._wakeup.Signal();
                else
                    _send.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(pump._flushPolicyChanged);
            }

            internal int Settle()
            {
                if (_send is not { IsCompleted: true } completed)
                    return 0;
                _send = null;
                completed.GetAwaiter().GetResult();
                var length = Current.Length;
                pump.ReleaseFlushedBatch(_held);
                return length;
            }

            internal async ValueTask JoinAsync(List<OwnedFrame> terminal)
            {
                try
                {
                    if (_send is { } send)
                    {
                        await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                        if (send.IsCompletedSuccessfully)
                            Settle();
                    }
                }
                finally
                {
                    terminal.AddRange(_held);
                    _held.Clear();
                }
            }
        }
    }
}
