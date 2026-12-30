namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        // Only the single pump reader touches this index, and only Peer cancels
        // create it. A cancel can pass unrelated requests, but not its own head.
        // Every staged frame still owns its original queue reservation and receipt.
        private StagedRequests? _staged;

        private bool TryReadRequest(out OwnedFrame frame)
        {
            if (_staged?.First is { } first)
            {
                frame = first.Value;
                _staged.Remove(first);
                if (_staged.First is null)
                    _staged = null;
                return true;
            }
            return _normalQueue.Reader.TryRead(out frame);
        }

        private bool TryReadProgress(OwnedFrame forwarding, out OwnedFrame frame)
        {
            while (_progressQueue.Reader.TryRead(out frame))
            {
                // Prior receive credits have necessarily been read from this FIFO.
                if (!frame.IsOrderedCancel || !HoldBehindRequest(frame, forwarding))
                    return true;
            }
            // All earlier controls are now selected or staged. Record this
            // observation before a publisher can refill the FIFO.
            if (_controlsBeforeBulk.Active)
                _controlsBeforeBulk.Finish();
            return false;
        }

        private bool HoldBehindRequest(OwnedFrame cancel, OwnedFrame forwarding)
        {
            var id = PeerFrameId(cancel).GetValueOrDefault();
            // A reverse request may still be waiting for physical admission. The
            // ordinary slot protects the head of the staged FIFO until it flushes.
            if (forwarding.Length != 0 && id != 0 && PeerFrameId(forwarding) == id)
            {
                (_staged ??= new()).HoldFirst(cancel);
                return true;
            }
            if (id != 0 && _staged?.HoldAfter(id, cancel) == true)
                return true;

            // Request publication happens before its cancel. Pull only up to the
            // matching request. If absent it is already in a physical batch or
            // flushed. Never examine an arbitrary MemoryManager after publication:
            // for unknown owners conservatively keep FIFO order.
            while (_normalQueue.Reader.TryRead(out var request))
            {
                var requestId = PeerFrameId(request);
                (_staged ??= new()).Append(requestId, request);
                if (id != 0 && requestId == id)
                    return _staged.HoldAfter(id, cancel);
            }
            if (forwarding.Length == 0 && _staged?.First is null)
                return false;
            if (id != 0 && _staged?.HasUnknown != true &&
                (forwarding.Length == 0 || PeerFrameId(forwarding) is not null))
                return false;
            (_staged ??= new()).Append(null, cancel);
            return true;
        }

        // Null is an opaque writer. Zero is a known, unrelated frame. In
        // particular, Bind and RPC IDs may have the same numeric value.
        private static long? PeerFrameId(OwnedFrame frame)
        {
            if (frame.Owner is not PooledByteBufferWriter || frame.Memory.Length < ProtocolV3Constants.HeaderBytes)
                return null;
            var header = frame.Memory.Span;
            var type = (ProtocolV2FrameType)header[1];
            return ContractBindingWire.IsRequestFrame(type) || type == ProtocolV2FrameType.Cancel
                ? BinaryPrimitives.ReadInt64LittleEndian(header[8..]) : 0;
        }

        private sealed class StagedRequests
        {
            private readonly LinkedList<OwnedFrame> _pending = new();
            private readonly Dictionary<long, LinkedListNode<OwnedFrame>> _tails = [];
            internal LinkedListNode<OwnedFrame>? First => _pending.First;
            internal bool HasUnknown => _tails.ContainsKey(0);

            internal void Append(long? id, OwnedFrame frame)
            {
                var node = _pending.AddLast(frame);
                if (id != 0)
                    _tails[id.GetValueOrDefault()] = node;
            }

            internal void HoldFirst(OwnedFrame frame) => _pending.AddFirst(frame);

            internal bool HoldAfter(long id, OwnedFrame cancel)
            {
                if (!_tails.TryGetValue(id, out var after))
                    return false;
                _tails[id] = _pending.AddAfter(after, cancel);
                return true;
            }

            internal void Remove(LinkedListNode<OwnedFrame> node)
            {
                var id = PeerFrameId(node.Value).GetValueOrDefault();
                if (_tails.GetValueOrDefault(id) == node)
                    _tails.Remove(id);
                if (_tails.GetValueOrDefault(0) == node)
                    _tails.Remove(0);
                _pending.RemoveFirst();
            }
        }
    }
}
