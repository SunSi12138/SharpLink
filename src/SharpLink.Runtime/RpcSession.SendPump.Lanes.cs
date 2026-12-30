namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private readonly int _responseQueueLimit;
        private Channel<OwnedFrame>? _responseQueue;
        private Channel<OwnedFrame>? _bulkQueue;

        // One atomic byte census enforces nested limits. Even a full request/bulk
        // budget leaves one reserve for replies and a separate one for controls.
        private int QueueLimit(RpcFramePriority priority) => priority switch
        {
            RpcFramePriority.Control => _maxQueuedBytes,
            RpcFramePriority.UnaryResponse => _responseQueueLimit,
            _ => _normalQueueLimit
        };

        private bool AllowsSingleOversizedFrame => _maxQueuedBytes < SmallQueueThreshold;

        private bool ExceedsLaneCapacity(OwnedFrame frame)
        {
            var limit = QueueLimit(frame.Priority);
            return limit != _maxQueuedBytes && frame.Length > limit && !AllowsSingleOversizedFrame;
        }

        private bool TryPublishFrame(OwnedFrame frame)
        {
            if (frame.IsWindowUpdate)
                return TryPublishWindowUpdate(frame);

            // Cancel uses reserved control bytes but must follow its request.
            var queue = frame.Priority switch
            {
                RpcFramePriority.Control when !frame.IsOrderedCancel ||
                    _session.ReverseTransport is not null || _session.PeerTransport is not null => _progressQueue,
                RpcFramePriority.UnaryResponse => GetLane(ref _responseQueue),
                RpcFramePriority.BulkStream => GetLane(ref _bulkQueue),
                _ => _normalQueue
            };
            // A late publisher can observe a newly installed lane after
            // Stop's channel snapshot. Recheck once the lane is visible.
            return Volatile.Read(ref _stopped) == 0 && queue.Writer.TryWrite(frame);
        }

        // Do not allocate stream or reply channels on request-only connections.
        private Channel<OwnedFrame> GetLane(ref Channel<OwnedFrame>? field)
        {
            var existing = Volatile.Read(ref field);
            if (existing is not null)
                return existing;
            var created = CreateFrameQueue();
            var lane = Interlocked.CompareExchange(ref field, created, null) ?? created;
            // Stop may have completed channels before this lane was published.
            if (Volatile.Read(ref _stopped) != 0)
                lane.Writer.TryComplete();
            return lane;
        }

        private bool HasNormalFrames() =>
            _staged?.First is not null || _normalQueue.Reader.TryPeek(out _) ||
            Volatile.Read(ref _responseQueue)?.Reader.TryPeek(out _) == true ||
            Volatile.Read(ref _bulkQueue)?.Reader.TryPeek(out _) == true;

        // Only the physical pump knows the final ordering, including staged requests
        // and reverse frames. A GoAway may overtake catalog updates but never an
        // already selected batch. Its direction alone stops advertising new work.
        private bool _forwardDraining;
        private bool _reverseDraining;

        private void ObserveGoAway(ProtocolV2FrameType type)
        {
            if (type == ProtocolV2FrameType.GoAway)
                _forwardDraining = true;
            else if (type == ReversePeerTransport.ReverseGoAway)
                _reverseDraining = true;
        }

        private bool TryReadApplicationFrame(out OwnedFrame frame)
        {
            // Snapshot the bulk head first. If a Request and its first chunk are
            // published between lane probes, never dequeue that new chunk using
            // an earlier observation of an empty request lane.
            var bulk = Volatile.Read(ref _bulkQueue);
            OwnedFrame head = default;
            var hasBulk = bulk is not null && bulk.Reader.TryPeek(out head);
            if (_staged?.First?.Value.IsOrderedCancel == true)
                return TryReadRequest(out frame);
            var replies = Volatile.Read(ref _responseQueue);
            if (replies is not null && replies.Reader.TryRead(out frame))
                return true;
            while (hasBulk ? TryReadRequestBeforeBulk(siblingsIdle: true, out frame) : TryReadRequest(out frame))
            {
                if (!(_forwardDraining && frame.OrderingType == ProtocolV2FrameType.ContractManifest) &&
                    !(_reverseDraining && frame.OrderingType == ReversePeerTransport.ReverseManifest))
                    return true;

                // Superseded snapshots need no write. Refund their reservations
                // and settle any reverse forwarding receipt before the next fence.
                ReleaseFlushedBatch([frame]);
            }
            if (!hasBulk)
                return false;

            // A zero-byte fence must also wait for controls left by a bounded
            // progress burst. The next outer iteration resumes that drain.
            if (head.Length == 0 && HasProgressFrames())
                return false;
            return TakeBulkHead(bulk!, out frame);
        }

        // Single reader, per bulk head: 0 before contention, positive while the
        // request prefix has priority, -1 once only newer requests can remain.
        private long _requestBytesBeforeBulk;

        private bool TryReadRequestBeforeBulk(bool siblingsIdle, out OwnedFrame frame)
        {
            var remaining = _requestBytesBeforeBulk;
            // An eligible Cancel still wins. A Cancel held behind a newer
            // request cannot give that request permanent precedence.
            if (remaining < 0 && _staged?.First?.Value.IsOrderedCancel != true &&
                siblingsIdle && !HasProgressFrames() &&
                Volatile.Read(ref _responseQueue)?.Reader.TryPeek(out _) != true)
            {
                frame = default;
                return false;
            }
            if (!TryReadRequest(out frame))
                return false;

            // Start only after observing the progress FIFO empty. Every
            // earlier Cancel has then been selected or staged, including
            // opaque owners conservatively appended to the staged tail.
            // The full Length of this request and the remaining older prefix
            // is still in _queuedBytes. In-flight batches and writers that
            // reserved before publishing can only increase this upper bound.
            // Staging preserves request FIFO but can splice in later Cancels,
            // so only ordinary dequeues count. Each pays at least one header.
            if (remaining >= 0 && !frame.IsOrderedCancel)
            {
                if (remaining == 0)
                {
                    if (HasProgressFrames())
                        return true;
                    remaining = Volatile.Read(ref _queuedBytes);
                }
                _requestBytesBeforeBulk = remaining <= frame.Length ? -1 : remaining - frame.Length;
            }
            return true;
        }

        private bool TakeBulkHead(Channel<OwnedFrame> bulk, out OwnedFrame frame)
        {
            // Only this reader can remove the head. A subsequent stream or
            // flush marker has its own prefix, even within the same batch.
            _requestBytesBeforeBulk = 0;
            return bulk.Reader.TryRead(out frame);
        }
    }
}
