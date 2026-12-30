using System.Threading.Channels;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        // The peer chooses these IDs. Keep them separate from local output stream IDs.
        private ConcurrentDictionary<string, ReverseStream>? _incoming;

        // An opening reserves one slot until its ACK. After cancellation retain only
        // the request ID and a monotonic deadline, never its reader or payload.
        private Dictionary<string, RpcDeadline>? _openings;

        // _sendGate permits a single writer. Reserve its stream ID under _peerGate
        // until the cancel frame is flushed, so an interleaved ACK cannot reuse it.
        private volatile string? _writingCancellation;

        private void PublishCallback(string id, Callback pending)
        {
            if (pending.Stream is null)
            {
                _pending.TryAdd(id, pending);
                return;
            }
            lock (_peerGate)
            {
                var openings = _openings ??= new(StringComparer.Ordinal);
                if (openings.Count >= Options.MaxPendingCallbacks)
                {
                    foreach (var (key, deadline) in openings)
                        if (deadline.IsExpired(TimeProvider.System)) openings.Remove(key);
                    if (openings.Count >= Options.MaxPendingCallbacks) throw Limit();
                }
                openings.Add(id, default);
                _pending.TryAdd(id, pending);
            }
        }

        private void RetireCallback(string id, ReverseStream? stream)
        {
            if (stream is null)
            {
                _pending.TryRemove(id, out _);
                return;
            }
            lock (_peerGate)
            {
                if (_pending.TryRemove(id, out _)) _openings!.Remove(id);
                stream.Close();
            }
        }

        private static string? ReadStreamId(JsonElement result)
            => result.ValueKind == JsonValueKind.Object && Unique(result)
                && result.TryGetProperty("streamId", out var key) && key.ValueKind == JsonValueKind.String
                && key.GetString() is { Length: > 0 and <= 256 } id ? id : null;

        private sealed class ReverseStream(Session session)
        {
            private readonly Lock _gate = new();
            private string? _id;
            private Callback? _callback;
            private long _next;
            private int _credit = session.Options.StreamWindow;
            private bool _closed;
            internal Channel<JsonElement> Items { get; } = Channel.CreateBounded<JsonElement>(session.Options.StreamWindow);

            internal void Open(JsonElement result, Callback callback)
            {
                lock (_gate)
                {
                    if (_closed) return;
                    if (ReadStreamId(result) is not { } id || session._writingCancellation == id ||
                        !session._incoming!.TryAdd(id, this))
                    {
                        if (callback.CanReceive) callback.Reply.TrySetException(InvalidReply());
                        return;
                    }
                    _id = id;
                    _callback = callback;
                }
            }

            internal void Accept(string method, JsonElement parameters)
            {
                lock (_gate)
                {
                    if (_closed || _callback is not { CanReceive: true } pending || pending.Reply.Task.IsCompleted) return;
                    var reply = pending.Reply;
                    if (method == "$/stream/complete")
                    {
                        if (!Number(parameters, "count", _next))
                            reply.TrySetException(InvalidReply());
                        else if (parameters.TryGetProperty("error", out var error))
                            reply.TrySetException(CallbackError(error));
                        else reply.TrySetResult(default);
                        return;
                    }

                    if (!Number(parameters, "seq", _next) || !parameters.TryGetProperty("data", out var data))
                        reply.TrySetException(InvalidReply());
                    else if (_credit == 0 || !Items.Writer.TryWrite(data.Clone()))
                        reply.TrySetException(Limit());
                    else
                    {
                        --_credit;
                        ++_next;
                    }
                }

                static bool Number(JsonElement parameters, string key, long expected)
                    => parameters.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt64(out var actual) && expected == actual;
            }

            internal async ValueTask CreditAsync(CancellationToken token)
            {
                if (!session.TryEnter(continuingStream: true)) return;
                try { await session.SendAsync(default, token, PublishCredit).ConfigureAwait(false); }
                finally { session.Leave(); }
            }

            private ReadOnlyMemory<byte> PublishCredit()
            {
                lock (_gate)
                {
                    // A slow writer can let completion win or allow the peer to send
                    // uncredited data. Grant credit only at the frame publication boundary.
                    if (_closed || _callback is not { CanReceive: true } pending || pending.Reply.Task.IsCompleted)
                        return default;
                    var message = session.Control("$/stream/credit", _id!);
                    ++_credit;
                    return message;
                }
            }

            internal string? Close()
            {
                lock (_gate)
                {
                    if (_closed) return _id;
                    _closed = true;
                    _callback = null;
                    if (_id is not null)
                        session._incoming!.TryRemove(new KeyValuePair<string, ReverseStream>(_id, this));
                    return _id;
                }
            }
        }

        private byte[] Control(string method, string id)
            // Re-encoding a peer-selected ID can require more bytes than the ACK.
            => Message(Math.Max(ErrorCapacity, Options.MaxJsonPayloadBytes), default, writer =>
            {
                writer.WriteString("method", method);
                writer.WriteStartObject("params");
                writer.WriteString(method == "$/cancelRequest" ? "id" : "streamId", id);
                if (method == "$/stream/credit") writer.WriteNumber("credit", 1);
                writer.WriteEndObject();
            });

        private ReadOnlyMemory<byte> PublishLateCancellation(string id)
        {
            lock (_peerGate)
                return _incoming!.ContainsKey(id) ? default : ReserveCancellation(id);
        }

        private ReadOnlyMemory<byte> ReserveCancellation(string id)
        {
            _writingCancellation = id;
            return Control("$/stream/cancel", id);
        }

        private async ValueTask CancelCallbackAsync(string id, ReverseStream? stream)
        {
            try { await SendAsync(default, _closed, PublishCancellation).ConfigureAwait(false); }
            catch (Exception) when (_closed.IsCancellationRequested) { }

            ReadOnlyMemory<byte> PublishCancellation()
            {
                // Serialize the decision with stream.Open and with the writer. If the
                // ACK wins, cancel by stream ID. Otherwise the pending opening remains
                // addressable so a late ACK can trigger the second control frame.
                lock (_peerGate)
                {
                    if (stream?.Close() is { } streamId) return ReserveCancellation(streamId);
                    if (!_pending.TryRemove(id, out _)) return default;
                    if (stream is not null)
                        _openings![id] = RpcDeadline.Create(Options.RequestTimeout, TimeProvider.System);
                    return Control("$/cancelRequest", id);
                }
            }
        }
    }
}
