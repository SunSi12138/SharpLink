using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    private sealed class TerminalWriteException(Exception inner)
        : SharpLinkException(SharpLinkErrorCode.Unavailable, "Could not deliver the stream terminal.", inner);

    private readonly struct ForwardInputs(Session.IncomingCall call, PayloadCodec codec) : IRpcClientStreamWriter
    {
        public ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            var producers = new Task[call.InputCount];
            for (var i = 0; i < producers.Length; i++)
            {
                var id = checked((ushort)(i + 1));
                producers[i] = sink.SendClientStreamAsync(requestId, id,
                    call.ReadAsync(id, codec, true, cancellationToken), codec, cancellationToken);
            }
            return new(Task.WhenAll(producers));
        }
    }

    internal sealed partial class Session
    {
        internal sealed record StreamLimits(int Active, int ItemBytes, int Window);
        private volatile StreamLimits? _limits;
        private readonly ConcurrentDictionary<string, IncomingCall> _uploads = new(StringComparer.Ordinal);
        private long _highestDialerCall;
        private readonly ByteBudget _streamBytes = new();
        internal long BufferedStreamBytes => Interlocked.Read(ref _streamBytes.Held);

        private sealed class ByteBudget
        {
            internal long Held;
        }

        // A completed callback can still have an ordered prefix queued for its
        // reader. Do not make the session root those buffers after retirement.
        // The finalizer owns only counters, never a session, channel or callback.
        private sealed class SlotCharge(ByteBudget budget)
        {
            private long _bytes;

            internal bool TryAdd(int size, int limit)
            {
                if (Interlocked.Add(ref budget.Held, size) > limit)
                {
                    Interlocked.Add(ref budget.Held, -size);
                    return false;
                }
                Interlocked.Add(ref _bytes, size);
                return true;
            }

            internal void Release(int size)
            {
                Interlocked.Add(ref _bytes, -size);
                Interlocked.Add(ref budget.Held, -size);
            }

            ~SlotCharge() => Interlocked.Add(ref budget.Held, -Interlocked.Exchange(ref _bytes, 0));
        }
        internal bool NegotiatedStreams => _limits is not null;

        private byte[] Negotiate(JsonElement id, JsonElement parameters)
        {
            if (!SupportsStreams) throw StreamingUnavailable();
            if (parameters.ValueKind != JsonValueKind.Object || !Unique(parameters) ||
                !parameters.TryGetProperty("extensions", out var extensions) ||
                extensions.ValueKind != JsonValueKind.Array ||
                extensions.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) throw Invalid();
            var enable = extensions.EnumerateArray().Any(x => x.ValueEquals("streams/1"));
            var limits = new StreamLimits(
                Math.Min(Options.MaxActiveStreams, Positive(parameters, "maxActiveStreams")),
                Math.Min(Math.Min(Options.MaxStreamItemBytes, Options.MaxJsonPayloadBytes), Positive(parameters, "maxItemBytes")),
                Math.Min(Options.StreamWindow, Positive(parameters, "window")));
            var reply = Message(Options.MaxJsonPayloadBytes, id, writer =>
            {
                writer.WriteStartObject("result");
                writer.WriteStartArray("extensions");
                if (enable) writer.WriteStringValue("streams/1");
                writer.WriteEndArray();
                writer.WriteNumber("maxActiveStreams", limits.Active);
                writer.WriteNumber("maxItemBytes", limits.ItemBytes);
                writer.WriteNumber("window", limits.Window);
                writer.WriteEndObject();
            });
            lock (_peerGate)
            {
                if (_limits is not null && (!enable || _limits != limits)) throw Invalid();
                if (enable) _limits = limits;
            }
            return reply;
        }

        private static SharpLinkException StreamingUnavailable()
            => new(SharpLinkErrorCode.Unimplemented, "An individual negotiated streams/1 request is required.");

        private static string Text(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw Invalid();

        private static int Positive(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number) && number > 0 ? number : throw Invalid();

        private static void RequireNumber(JsonElement obj, string name, long expected)
        {
            if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt64(out var number) || number != expected) throw Invalid();
        }

        private byte[] StreamFrame(string action, string call, string? slot = null, Action<Utf8JsonWriter>? body = null)
            => Message(action == "item" ? Options.MaxJsonPayloadBytes : Math.Max(ErrorCapacity, Options.MaxJsonPayloadBytes),
                default, writer =>
                {
                    writer.WriteString("method", "$/stream/" + action);
                    writer.WriteStartObject("params");
                    writer.WriteString("call", call);
                    if (slot is not null) writer.WriteString("slot", slot);
                    body?.Invoke(writer);
                    writer.WriteEndObject();
                });

        private IncomingCall OpenIncoming(Route route, Call call, JsonElement descriptor, bool wrapped)
        {
            var limits = _limits ?? throw StreamingUnavailable();
            if (descriptor.ValueKind != JsonValueKind.Object || !Unique(descriptor) ||
                wrapped != (route.Kind == RpcMethodKind.OneWay) || !route.HasInputs && !route.HasOutput)
                throw Invalid();
            RequireNumber(descriptor, "version", 1);
            var name = Text(descriptor, "call");
            if (!name.StartsWith("d:", StringComparison.Ordinal) || name.Length is < 3 or > 21 ||
                name[2] == '0' || !long.TryParse(name.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal)
                || ordinal <= 0) throw Invalid();
            // Reserve before any asynchronous admission. Later controls must target this exact call,
            // even while the admission queue or the writer is blocked.
            lock (_peerGate)
            {
                if (ordinal <= _highestDialerCall) throw Invalid();
                _highestDialerCall = ordinal;
            }
            if (!descriptor.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Array ||
                inputs.GetArrayLength() != (route.Method.Streams?.Count ?? 0)) throw Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var input in inputs.EnumerateArray())
                if (input.ValueKind != JsonValueKind.String || !names.Add(input.GetString()!)) throw Invalid();
            foreach (var field in route.Method.Streams ?? [])
                if (field.Name == "$out" || !names.Contains(field.Name)) throw Invalid();
            var outputCredit = route.HasOutput ? Positive(descriptor, "outputCredit") : 0;
            if (outputCredit > limits.Window || !route.HasOutput && descriptor.TryGetProperty("outputCredit", out _))
                throw Invalid();
            if (Interlocked.Increment(ref _streamCount) > limits.Active)
            {
                Interlocked.Decrement(ref _streamCount);
                throw Limit();
            }
            try
            {
                var incoming = new IncomingCall(this, name, call, route, limits, outputCredit);
                if (!_uploads.TryAdd(name, incoming)) throw Invalid();
                return incoming;
            }
            catch
            {
                Interlocked.Decrement(ref _streamCount);
                throw;
            }
        }

        // One bounded queue per schema slot. Charge actual, detached payload bytes. The protocol
        // counter is distinct from channel capacity because a read may precede credit publication.
        private sealed class ReceiveSlot(Session session, StreamLimits limits, Func<string> call, string slot)
        {
            private readonly SlotCharge _charge = new(session._streamBytes);
            private readonly Channel<ReadOnlyMemory<byte>> _queue =
                Channel.CreateBounded<ReadOnlyMemory<byte>>(limits.Window);
            private int _credit = limits.Window;
            private int _reader;
            private readonly Lock _gate = new();
            private bool _closed;
            internal bool Complete { get; private set; }
            internal long Count { get; private set; }

            internal void Receive(string method, JsonElement parameters, SharpLinkContractSchema schema,
                int type, bool nullable)
            {
                lock (_gate)
                {
                    if (_closed) return;
                    if (Complete) throw Invalid();
                    if (method == "$/stream/complete")
                    {
                        RequireNumber(parameters, "count", Count);
                        Complete = true;
                        _queue.Writer.TryComplete();
                        return;
                    }
                    if (method != "$/stream/item" || !parameters.TryGetProperty("data", out var data))
                        throw Invalid();
                    // Spending ungranted credit is a protocol error in either direction.
                    if (_credit <= 0) throw Invalid();
                    if (!nullable && data.ValueKind == JsonValueKind.Null)
                        throw slot == "$out" ? UnexpectedNullResponse() : Invalid();
                    RequireNumber(parameters, "seq", Count);
                    var utf8 = Encoding.UTF8.GetBytes(data.GetRawText());
                    if (utf8.Length > limits.ItemBytes) throw Limit();
                    using var buffer = new BoundedWriter(limits.ItemBytes);
                    try
                    {
                        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(utf8, schema, type, buffer,
                            session.Options.MaxJsonDepth);
                    }
                    catch (Exception e) when (e is not SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted })
                    {
                        throw Invalid();
                    }
                    var size = buffer.WrittenCount;
                    if (!_charge.TryAdd(size, session.Options.MaxBufferedStreamBytes)) throw Limit();
                    if (!_queue.Writer.TryWrite(buffer.WrittenSpan.ToArray()))
                    {
                        _charge.Release(size);
                        throw Limit();
                    }
                    --_credit;
                    ++Count;
                }
            }

            internal async IAsyncEnumerable<T> ReadAsync<T>(IRpcCodec<T> codec, bool nullable,
                CancellationToken token, [EnumeratorCancellation] CancellationToken reader = default)
            {
                if (Interlocked.Exchange(ref _reader, 1) != 0) throw Invalid();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, reader);
                await foreach (var bytes in _queue.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
                {
                    _charge.Release(bytes.Length);
                    linked.Token.ThrowIfCancellationRequested();
                    var item = codec.Deserialize(new ReadOnlySequence<byte>(bytes));
                    if (!nullable && item is null) throw Invalid();
                    yield return item!;
                    lock (_gate) if (_closed || Complete) continue;
                    await session.SendAsync(default, linked.Token, () =>
                    {
                        lock (_gate)
                        {
                            if (_closed || Complete) return default;
                            var frame = session.StreamFrame("credit", call(), slot, w => w.WriteNumber("credit", 1));
                            ++_credit;
                            return frame;
                        }
                    }).ConfigureAwait(false);
                }
            }

            internal void Close(bool discard)
            {
                lock (_gate)
                {
                    _closed = true;
                    _queue.Writer.TryComplete();
                    if (discard)
                    {
                        while (_queue.Reader.TryRead(out var bytes)) _charge.Release(bytes.Length);
                        GC.SuppressFinalize(_charge);
                    }
                }
            }
        }

        internal sealed class IncomingCall : IDisposable
        {
            private readonly Session _session;
            private readonly Call _call;
            private readonly Route _route;
            private readonly StreamLimits _limits;
            private readonly Dictionary<string, SchemaFieldDescriptor> _fields;
            private readonly ReceiveSlot[] _inputs;
            private readonly TaskCompletionSource? _receipt;
            private int _completedInputs;
            private readonly Lock _gate = new();
            private bool _accepted;
            private bool _terminal;
            private SharpLinkException? _error;
            private readonly CancellationTokenRegistration _eof;
            internal string Name { get; }
            internal OutputStream? Output { get; }
            internal int InputCount => _inputs.Length;
            internal bool OneWay => _receipt is not null;
            internal bool Received => _receipt?.Task.IsCompletedSuccessfully == true;

            internal IncomingCall(Session session, string name, Call call, Route route, StreamLimits limits, int outputCredit)
            {
                _session = session;
                _call = call;
                _route = route;
                _limits = limits;
                Name = name;
                _fields = (route.Method.Streams ?? []).ToDictionary(f => f.Name, StringComparer.Ordinal);
                _inputs = new ReceiveSlot[_fields.Count];
                foreach (var field in _fields.Values)
                    _inputs[field.Slot] = new ReceiveSlot(session, limits, () => name, field.Name);
                if (route.Kind == RpcMethodKind.OneWay)
                    _receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (route.HasOutput)
                {
                    Output = new OutputStream(name, session.Options, route, session, session._inputEnded,
                        limits, outputCredit);
                }
                _eof = session._inputEnded.Register(call.Cancel);
            }

            internal IAsyncEnumerable<T> ReadAsync<T>(ushort streamId, IRpcCodec<T> codec, bool nullable,
                CancellationToken token) => streamId == 0 || streamId > _inputs.Length ? throw Invalid()
                    : _inputs[streamId - 1].ReadAsync(codec, nullable, token);

            internal ValueTask AcceptAsync()
                => _session.SendAsync(default, _call.Token, () =>
                {
                    var frame = _session.StreamFrame("accepted", Name, body: w =>
                    {
                        w.WriteStartObject("inputCredit");
                        foreach (var field in _fields.Values) w.WriteNumber(field.Name, _limits.Window);
                        w.WriteEndObject();
                    });
                    lock (_gate)
                    {
                        _call.ThrowIfCancellationRequested();
                        if (_error is not null) throw _error;
                        _accepted = true;
                    }
                    return frame;
                });

            internal void Control(string method, JsonElement parameters)
            {
                lock (_gate)
                {
                    if (_terminal || _error is not null || _call.Cancellation.IsSignalled) return;
                    SharpLinkException error;
                    try
                    {
                        if (method == "$/stream/cancel")
                            error = new SharpLinkException(SharpLinkErrorCode.Cancelled, "Stream cancelled.");
                        else
                        {
                            if (!_accepted || !Unique(parameters)) throw Invalid();
                            var slot = Text(parameters, "slot");
                            if (slot == "$out" && Output is not null && method == "$/stream/credit")
                                Output.Credit.Release(Positive(parameters, "credit"));
                            else if (_fields.TryGetValue(slot, out var field))
                            {
                                _inputs[field.Slot].Receive(method, parameters, _route.Schema, field.TypeIndex, field.IsNullable);
                                if (_receipt is not null && method == "$/stream/complete" && ++_completedInputs == _inputs.Length)
                                {
                                    // Compete with cancellation after validating the last count.
                                    // Finish takes this lock before observing the decision.
                                    if (!_call.Cancellation.TryFinishStream()) return;
                                    _terminal = true;
                                    _receipt.SetResult();
                                }
                            }
                            else throw Invalid();
                            return;
                        }
                    }
                    catch (SharpLinkException failure) { error = failure; }
                    catch (SemaphoreFullException) { error = Invalid(); }

                    // A deadline, transport close or cancellation by id may have
                    // won during validation. Only the winner can override Map.
                    if (!_call.Cancellation.TryReserveStop()) return;
                    _error = error;
                }
                _call.Cancellation.PublishCancellation();
            }

            internal async ValueTask<ReadOnlyMemory<byte>> WaitForReceiptAsync(Task execution, CancellationToken token)
            {
                await Task.WhenAny(_receipt!.Task, execution).WaitAsync(token).ConfigureAwait(false);
                // Completing the last queue can wake a handler that throws immediately.
                // Serialize with Control so the receipt wins even if execution finishes first.
                lock (_gate)
                {
                    if (Received) return default;
                    FinishLocked();
                }
                // Early completion still needs stop frames for unfinished producers.
                await execution.ConfigureAwait(false);
                return default;
            }

            // Closing the stream and closing its JSON request to explicit
            // cancellation must have the same decision point. An early
            // return can still need a stop frame for each unfinished input.
            private void FinishLocked()
            {
                if (_terminal) return;
                // A request-ID cancellation can win before its waiter wakes.
                // Preserve that outcome even when the handler then faults.
                if (!_call.Cancellation.TryFinishStream() && _error is null)
                    _error = _call.Map(new OperationCanceledException(_call.Token), detailed: false);
                _terminal = true;
            }

            internal SharpLinkException? Finish()
            {
                lock (_gate)
                {
                    FinishLocked();
                    return _error;
                }
            }

            internal async ValueTask<byte[]> SuccessAsync(JsonElement id, ReadOnlyMemory<byte> result,
                CancellationToken transport)
            {
                if (Finish() is { } failure) throw failure;
                if (Received) return ResponseMessage(_session.Options.MaxJsonPayloadBytes, id, _route, default);

                // Finish already decided the result. A later deadline still stops
                // physical handler work, but only disconnect or the per-frame
                // write timeout in SendAsync can interrupt terminal delivery.
                foreach (var field in _fields.Values)
                {
                    var input = _inputs[field.Slot];
                    input.Close(discard: true);
                    if (!input.Complete)
                        await SendTerminalAsync(_session.StreamFrame("stop", Name, field.Name), transport)
                            .ConfigureAwait(false);
                }
                if (Output is null) return ResponseMessage(_session.Options.MaxJsonPayloadBytes, id, _route, result);
                var count = Output.Count;
                var response = Message(_session.Options.MaxJsonPayloadBytes, id, w =>
                {
                    w.WriteStartObject("result");
                    w.WriteString("call", Name);
                    w.WriteNumber("count", count);
                    w.WriteEndObject();
                });
                await SendTerminalAsync(_session.StreamFrame("complete", Name, "$out", w => w.WriteNumber("count", count)),
                    transport).ConfigureAwait(false);
                return response;
            }

            private async ValueTask SendTerminalAsync(ReadOnlyMemory<byte> frame, CancellationToken transport)
            {
                // A cancelled transport write is independent of the call timer.
                // Keep frame construction and result encoding outside this catch.
                try { await _session.SendAsync(frame, transport).ConfigureAwait(false); }
                catch (Exception error) { throw new TerminalWriteException(error); }
            }

            private void DiscardInputs()
            {
                foreach (var input in _inputs) input.Close(discard: true);
            }

            public void Dispose()
            {
                Finish();
                _eof.Dispose();
                _session._uploads.TryRemove(Name, out _);
                // A OneWay receipt ends the wire call, but unread items remain charged
                // to the session until the handler consumes them or Call.Release runs.
                if (!Received) DiscardInputs();
            }

            // The negotiated stream reservation bounds physical work, including
            // cancelled producers and handlers still draining a OneWay upload.
            internal void Release()
            {
                if (Received) DiscardInputs();
                Output?.Credit.Dispose();
                Interlocked.Decrement(ref _session._streamCount);
            }
        }
    }
}
