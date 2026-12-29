using System.Threading.Channels;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        // The peer chooses these IDs. Keep them separate from local output stream IDs.
        private ConcurrentDictionary<string, ReverseStream>? _incoming;

        private sealed class ReverseStream(Session session)
        {
            private readonly Lock _gate = new();
            private string? _id;
            private TaskCompletionSource<JsonElement>? _reply;
            private long _next;
            private int _credit = session.Options.StreamWindow;
            private bool _closed;
            internal Channel<JsonElement> Items { get; } = Channel.CreateBounded<JsonElement>(session.Options.StreamWindow);

            internal void Open(JsonElement result, TaskCompletionSource<JsonElement> reply)
            {
                lock (_gate)
                {
                    if (_closed) return;
                    if (result.ValueKind != JsonValueKind.Object || !Unique(result)
                        || !result.TryGetProperty("streamId", out var key) || key.ValueKind != JsonValueKind.String
                        || key.GetString() is not { Length: > 0 and <= 256 } id || !session._incoming!.TryAdd(id, this))
                    {
                        reply.TrySetException(InvalidReply());
                        return;
                    }
                    _id = id;
                    _reply = reply;
                }
            }

            internal void Accept(string method, JsonElement parameters)
            {
                lock (_gate)
                {
                    if (_closed || _reply is not { } reply || reply.Task.IsCompleted) return;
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
                    if (_closed || _reply!.Task.IsCompleted) return default;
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
                    if (_id is not null)
                        session._incoming!.TryRemove(new KeyValuePair<string, ReverseStream>(_id, this));
                    return _id;
                }
            }
        }

        private byte[] Control(string method, string id)
            => Message(Options.MaxJsonPayloadBytes, default, writer =>
            {
                writer.WriteString("method", method);
                writer.WriteStartObject("params");
                writer.WriteString(method == "$/cancelRequest" ? "id" : "streamId", id);
                if (method == "$/stream/credit") writer.WriteNumber("credit", 1);
                writer.WriteEndObject();
            });

        private async ValueTask CancelCallbackAsync(string id, ReverseStream? stream)
        {
            _pending.TryRemove(id, out _);
            var message = stream?.Close() is { } streamId
                ? Control("$/stream/cancel", streamId) : Control("$/cancelRequest", id);
            try { await SendAsync(message, _closed).ConfigureAwait(false); }
            catch (Exception) when (_closed.IsCancellationRequested) { }
        }
    }
}
