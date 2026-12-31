using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        private async ValueTask<byte[]?> BatchAsync(JsonElement root, CancellationToken token, bool controlsOnly)
        {
            var length = root.GetArrayLength();
            if (length == 0) return InvalidRequest();
            if (length > Options.MaxBatchSize) return Error(default, Limit());

            using var permits = new SemaphoreSlim(Math.Min(length, Options.MaxConcurrentRequests));
            var responses = new BatchResponses(length, Options.MaxJsonPayloadBytes);
            var items = new Task[length];
            var index = 0;
            // Start in wire order without awaiting an unfinished call. Controls bypass the
            // permit wait, including when every admitted method is waiting for cancellation.
            foreach (var item in root.EnumerateArray())
            {
                items[index] = DispatchItemAsync(item, index);
                index++;
            }

            await Task.WhenAll(items).ConfigureAwait(false);
            return responses.Encode();

            async Task DispatchItemAsync(JsonElement item, int slot)
            {
                byte[]? reply;
                try
                {
                    var itemBytes = Encoding.UTF8.GetByteCount(item.GetRawText());
                    reply = await SingleAsync(item, permits, itemBytes, token, controlsOnly).ConfigureAwait(false);
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or DecoderFallbackException)
                {
                    reply = InvalidRequest(parse: true);
                }
                if (reply is not null) responses.Store(slot, reply);
            }
        }
    }

    // Retain at most one payload of encoded replies across all completed items. Collapse
    // later large replies first, irrespective of completion order. Notification execution
    // and session controls are independent of the size of earlier replies.
    private sealed class BatchResponses(int length, int limit)
    {
        private readonly byte[]?[] _replies = new byte[length][];
        private readonly SortedSet<int> _candidates = [];
        private readonly Lock _gate = new();
        private int _bytes = 1; // '[' plus one comma or closing bracket for each reply.
        private bool _overflow;

        internal void Store(int index, byte[] reply)
        {
            lock (_gate)
            {
                if (_overflow) return;
                _replies[index] = reply;
                _bytes += reply.Length + 1;
                _candidates.Add(index);
                while (_bytes > limit && _candidates.Count != 0)
                {
                    var last = _candidates.Max;
                    _candidates.Remove(last);
                    var current = _replies[last]!;
                    using var document = JsonDocument.Parse(current, new JsonDocumentOptions { MaxDepth = 1024 });
                    var replacement = Error(document.RootElement.GetProperty("id"), Limit());
                    if (replacement.Length >= current.Length) continue;
                    _replies[last] = replacement;
                    _bytes -= current.Length - replacement.Length;
                }
                // Even the smallest combination of replies and per-ID errors cannot fit.
                // Finish all calls before reporting a single batch-level limit error.
                _overflow = _bytes > limit;
            }
        }

        internal byte[]? Encode()
        {
            if (_overflow) return Error(default, new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                "Batch response exceeds the limit. Operations may have completed. Do not replay writes."));
            if (_bytes == 1) return null;
            var result = new byte[_bytes];
            var offset = 0;
            foreach (var reply in _replies)
            {
                if (reply is null) continue;
                result[offset] = offset == 0 ? (byte)'[' : (byte)',';
                reply.CopyTo(result, ++offset);
                offset += reply.Length;
            }
            result[offset] = (byte)']';
            return result;
        }
    }
}
