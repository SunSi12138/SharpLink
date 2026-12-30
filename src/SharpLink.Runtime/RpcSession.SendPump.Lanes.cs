namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private readonly int _responseQueueLimit;
        private Channel<OwnedFrame>? _responseQueue;
        private Channel<OwnedFrame>? _bulkQueue;
        private int _peerReplyBytes;

        private static int ComputeProgressReserveBytes(int maxQueuedBytes, bool peer)
        {
            if (maxQueuedBytes < SmallQueueThreshold)
            {
                // Peer keeps the larger reserves needed for bidirectional progress.
                // Ordinary queues keep three quarters for new work. Below 256 bytes
                // even an eighth cannot hold a 32-byte reply; preserve 4.0 packing.
                if (peer)
                    return Math.Min(ProgressReserveMinimumBytes, maxQueuedBytes / 4);
                return maxQueuedBytes >= OrdinarySmallQueueMinimum ? maxQueuedBytes / 8 : 0;
            }
            return Math.Clamp(maxQueuedBytes / ProgressReserveDivisor,
                ProgressReserveMinimumBytes, ProgressReserveMaximumBytes);
        }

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
                RpcFramePriority.UnaryResponse => ReplyLane(frame.Length),
                RpcFramePriority.BulkStream => GetLane(ref _bulkQueue),
                _ => _normalQueue
            };
            // A late publisher can observe a newly installed lane after
            // Stop's channel snapshot. Recheck once the lane is visible.
            if (Volatile.Read(ref _stopped) == 0 && queue.Writer.TryWrite(frame))
                return true;
            if (frame.Priority == RpcFramePriority.UnaryResponse && _session.SupportsPeerRpc)
                Interlocked.Add(ref _peerReplyBytes, -frame.Length);
            return false;
        }

        private Channel<OwnedFrame> ReplyLane(int length)
        {
            var lane = GetLane(ref _responseQueue);
            // Already charged in _queuedBytes. Publish the subset first so
            // the reader can remove its charge immediately on selection.
            if (_session.SupportsPeerRpc)
                Interlocked.Add(ref _peerReplyBytes, length);
            return lane;
        }

        // Only asynchronous response producers can wait. Keep the dedicated
        // reserve available even when a normal writer is pinned before publish.
        private bool DeferReply(int bytes)
        {
            var queue = Volatile.Read(ref _capacityChanged);
            if (queue is null || Volatile.Read(ref queue.ForwardedNormal) is not { } waiting)
                return false;

            var reserve = _responseQueueLimit - _normalQueueLimit;
            return Volatile.Read(ref _peerReplyBytes) > reserve - bytes &&
                QueuedBytes > _responseQueueLimit - waiting.Length - (long)bytes;
        }

        private void AdmitForwardedNormal()
        {
            var queue = Volatile.Read(ref _capacityChanged);
            if (queue is null || Volatile.Read(ref queue.ForwardedNormal) is null)
                return;

            // Only this reader can select and refund a published reply. While
            // it is here those bytes are still in the total, so counting them
            // towards the reserve cannot give ordinary work any of its space.
            var credit = Math.Min(Volatile.Read(ref _peerReplyBytes), _responseQueueLimit - _normalQueueLimit);
            if (credit > 0)
                ResumePendingEnqueues(credit);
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

        private interface IReplyPolicy
        {
            bool TryRead(SendPump pump, ChannelReader<OwnedFrame> reader, bool hasBulk, bool fence,
                out OwnedFrame frame, out bool deferred);
        }

        private struct OrdinaryReplies : IReplyPolicy
        {
            private const int MaxBurst = 8;
            private int _burst;
            private LanePrefix _prefix;

            public bool TryRead(SendPump pump, ChannelReader<OwnedFrame> reader, bool hasBulk, bool fence,
                out OwnedFrame frame, out bool deferred)
            {
                deferred = false;
                if (_burst == MaxBurst)
                {
                    _burst = 0;
                    // A hot catalog update uses the request lane even on a
                    // non-Peer server. Probe it once per burst so that a
                    // reply-only batch can still continue without flushing.
                    if (hasBulk || pump._staged?.First is not null || pump._normalQueue.Reader.TryPeek(out _))
                    {
                        deferred = !_prefix.Done;
                        frame = default;
                        return false;
                    }
                }
                if (!reader.TryRead(out frame))
                {
                    _burst = 0;
                    return false;
                }

                // Keep the burst across physical flushes. Consuming a bulk
                // head resets the policy, including the prefix for a new fence.
                _burst++;
                if (fence)
                {
                    _prefix.Start(pump);
                    _prefix.Charge(frame.Length);
                }
                return true;
            }
        }

        private struct PeerReplies : IReplyPolicy
        {
            private const int MaxBurst = 8;
            private int _burst;
            private LanePrefix _prefix;

            public bool TryRead(SendPump pump, ChannelReader<OwnedFrame> reader, bool hasBulk, bool fence,
                out OwnedFrame frame, out bool deferred)
            {
                if (_burst == MaxBurst)
                {
                    deferred = !_prefix.Done;
                    _burst = 0;
                    frame = default;
                    return false;
                }

                deferred = false;
                pump.AdmitForwardedNormal();
                if (!reader.TryRead(out frame))
                {
                    _burst = 0;
                    return false;
                }

                Interlocked.Add(ref pump._peerReplyBytes, -frame.Length);
                // Count only actual contention, across batches and flushes.
                _burst = hasBulk || pump._staged is not null || pump._normalQueue.Reader.TryPeek(out _)
                    ? _burst + 1 : 0;
                if (fence)
                {
                    _prefix.Start(pump);
                    _prefix.Charge(frame.Length);
                }
                return true;
            }
        }

        // At the first contested read, all older frames of this lane are
        // still charged to the queue. New arrivals can extend the FIFO,
        // never this upper bound. Spend it only on this lane's own bytes.
        private struct LanePrefix
        {
            private long _bytes;
            internal readonly bool Active => _bytes > 0;
            internal readonly bool Done => _bytes < 0;

            internal void Start(SendPump pump)
            {
                if (_bytes == 0)
                    _bytes = Volatile.Read(ref pump._queuedBytes);
            }

            internal void Finish() => _bytes = -1;

            internal void Charge(int length)
            {
                if (Active)
                    _bytes = _bytes <= length ? -1 : _bytes - length;
            }
        }

        private bool TryReadApplicationFrame<TReplies>(ref TReplies policy, out OwnedFrame frame)
            where TReplies : struct, IReplyPolicy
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
            var deferred = false;
            if (replies is not null && policy.TryRead(this, replies.Reader, hasBulk, hasBulk && head.Length == 0,
                out frame, out deferred))
                return true;
            while (hasBulk ? TryReadRequestBeforeBulk(controlIdle: true, out frame) : TryReadRequest(out frame))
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

            // The next outer iteration resumes either bounded burst. Do not
            // let a fence bypass unaccounted replies or earlier controls.
            if (head.Length == 0 && (deferred || !EarlierControlsCovered(controlIdle: true)))
                return false;
            policy = default;
            return TakeBulkHead(bulk!, out frame);
        }

        private LanePrefix _controlsBeforeBulk;
        private LanePrefix _requestsBeforeBulk;

        private bool EarlierControlsCovered(bool controlIdle)
        {
            // A steady stream of credits need never leave the control FIFO
            // or reverse slot idle. Only the prefix older than this bulk head
            // can delay the start of the request allowance or block a fence.
            if (!_controlsBeforeBulk.Done)
            {
                if (controlIdle && !HasProgressFrames())
                    _controlsBeforeBulk.Finish();
                else
                    _controlsBeforeBulk.Start(this);
            }
            return _controlsBeforeBulk.Done;
        }

        private bool TryReadRequestBeforeBulk(bool controlIdle, out OwnedFrame frame)
        {
            if (_requestsBeforeBulk.Done && _staged?.First?.Value.IsOrderedCancel != true)
            {
                frame = default;
                return false;
            }
            if (!TryReadRequest(out frame))
                return false;

            // Snapshot requests only after all earlier controls have been
            // selected or staged. Even an opaque Cancel appended at the
            // staged tail is now covered. Later Cancels can splice into the
            // FIFO, so they must not spend the ordinary request allowance.
            if (!frame.IsOrderedCancel && EarlierControlsCovered(controlIdle))
            {
                _requestsBeforeBulk.Start(this);
                _requestsBeforeBulk.Charge(frame.Length);
            }
            return true;
        }

        private void ResetBulkPrefixes()
        {
            _controlsBeforeBulk = default;
            _requestsBeforeBulk = default;
        }

        private bool TakeBulkHead(Channel<OwnedFrame> bulk, out OwnedFrame frame)
        {
            // Only this reader can remove the head. A subsequent stream or
            // flush marker has its own prefix, even within the same batch.
            ResetBulkPrefixes();
            return bulk.Reader.TryRead(out frame);
        }
    }
}
