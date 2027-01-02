using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        private readonly ConcurrentDictionary<string, OutgoingCall> _outgoing = new(StringComparer.Ordinal);
        private long _listenerSequence;

        // Reverse requests use the same slot and terminal rules, with the listener as producer.
        // Publish under the transport writer so concurrently opened calls have increasing wire ordinals.
        private sealed class OutgoingCall : IRpcClientStreamSink
        {
            private sealed class Producer(SchemaFieldDescriptor field, int window)
            {
                internal readonly SchemaFieldDescriptor Field = field;
                internal readonly SendCredit Credit = new(0, window);
                internal readonly CancellationTokenSource Stop = new();
                internal bool Closed;
                internal int Claimed;
            }

            private readonly Session _session;
            private readonly SharpLinkContractSchema _schema;
            private readonly SchemaMethodDescriptor _method;
            private readonly IRpcClientStreamWriter? _writer;
            private readonly StreamLimits _limits;
            private readonly Dictionary<string, Producer> _slots;
            private readonly Lock _gate = new();
            private readonly TaskCompletionSource _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly CancellationTokenSource _finished = new();
            private Task? _production, _stopping;
            private Callback? _pending;
            private long _ordinal;
            private string _name = "";
            private bool _terminal;
            internal ReceiveSlot? Output { get; }

            internal OutgoingCall(Session session, PeerContract contract, SchemaMethodDescriptor method,
                IRpcClientStreamWriter? writer, bool output)
            {
                _session = session;
                _schema = contract.Schema;
                _method = method;
                _writer = writer;
                _limits = session._limits ?? throw StreamingUnavailable();
                _slots = (method.Streams ?? []).ToDictionary(f => f.Name, f => new Producer(f, _limits.Window),
                    StringComparer.Ordinal);
                if (output) Output = new ReceiveSlot(session, _limits, () => _name, "$out");
            }

            internal void Publish(Callback callback)
            {
                _ordinal = checked(++_session._listenerSequence);
                _name = FormattableString.Invariant($"l:{_ordinal}");
                _pending = callback;
                if (!_session._outgoing.TryAdd(_name, this)) throw Invalid();
            }

            internal void Describe(Utf8JsonWriter writer)
            {
                writer.WriteStartObject("streams");
                writer.WriteNumber("version", 1);
                writer.WriteString("call", _name);
                writer.WriteStartArray("inputs");
                foreach (var name in _slots.Keys) writer.WriteStringValue(name);
                writer.WriteEndArray();
                if (Output is not null) writer.WriteNumber("outputCredit", _limits.Window);
                writer.WriteEndObject();
            }

            internal void Start(CancellationToken token)
            {
                if (_writer is not null) _production = ProduceAsync(token);
            }

            private async Task ProduceAsync(CancellationToken token)
            {
                using var linked = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, token, _finished.Token);
                try
                {
                    // The peer can accept while the opening write is still flushing.
                    // Never run a synchronous MoveNext on the logical reply path.
                    await _accepted.Task.WaitAsync(linked.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    linked.Token.ThrowIfCancellationRequested();
                    await _writer!.WriteAsync(this, _ordinal, linked.Token).ConfigureAwait(false);
                }
                catch (Exception error) { _pending!.Reply.TrySetException(error); }
            }

            public async Task SendClientStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
                IRpcCodec<T> codec, CancellationToken cancellationToken = default)
            {
                var field = _method.Streams!.Single(f => f.Slot == streamId - 1);
                var producer = _slots[field.Name];
                if (Interlocked.Exchange(ref producer.Claimed, 1) != 0) throw Invalid();
                using var linked = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken, producer.Stop.Token);
                var token = linked.Token;
                // Checked under _gate. Slot stops and call terminals are visible
                // before cancellation callbacks reach the user enumerator.
                bool CanProduce() => !_terminal && !producer.Closed &&
                    _pending is { CanReceive: true } pending && !pending.Reply.Task.IsCompleted;

                try
                {
                    // The generated writer starts inputs in order. A synchronous MoveNext
                    // can depend on a sibling, so let the writer start all of them.
                    if (_slots.Count > 1) await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    token.ThrowIfCancellationRequested();
                    lock (_gate) if (!CanProduce()) return;
                    long sequence = 0;
                    using var binary = new BoundedWriter(_limits.ItemBytes);
                    await foreach (var item in stream.WithCancellation(token).ConfigureAwait(false))
                    {
                        await producer.Credit.ReserveAsync(token).ConfigureAwait(false);
                        lock (_gate) if (!CanProduce()) return;
                        if (item is null && !field.IsNullable) throw Invalid();
                        binary.Clear();
                        codec.Serialize(item, binary);
                        var frame = _session.StreamFrame("item", _name, field.Name, w =>
                        {
                            w.WriteNumber("seq", sequence);
                            w.WritePropertyName("data");
                            var start = w.BytesCommitted + w.BytesPending;
                            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(binary.WrittenSpan, _schema,
                                field.TypeIndex, w);
                            if (w.BytesCommitted + w.BytesPending - start > _limits.ItemBytes) throw Limit();
                        });
                        // Stop and protocol faults can arrive while this item waits for the writer.
                        await _session.SendAsync(default, token, () =>
                        {
                            lock (_gate)
                            {
                                if (!CanProduce()) return default;
                                producer.Credit.Spend();
                                return frame;
                            }
                        }).ConfigureAwait(false);
                        // A frame already being flushed cannot be interrupted.
                        // Recheck before pulling even one more item to detect End.
                        lock (_gate) if (!CanProduce()) return;
                        sequence++;
                    }
                    await _session.SendAsync(default, token, () =>
                    {
                        lock (_gate)
                        {
                            if (!CanProduce()) return default;
                            producer.Closed = true;
                            return _session.StreamFrame("complete", _name, field.Name, w => w.WriteNumber("count", sequence));
                        }
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (producer.Stop.IsCancellationRequested) { }
                catch (Exception error)
                {
                    // Do not wait for a sibling blocked on input or credit to surface the first fault.
                    _pending!.Reply.TrySetException(error);
                    throw;
                }
            }

            internal void Control(string method, JsonElement parameters)
            {
                Producer? stop = null;
                lock (_gate)
                {
                    if (_terminal || _pending is not { CanReceive: true } pending || pending.Reply.Task.IsCompleted) return;
                    try
                    {
                        if (!Unique(parameters)) throw Invalid();
                        if (method == "$/stream/cancel")
                            throw new SharpLinkException(SharpLinkErrorCode.Cancelled, "Stream cancelled.");
                        if (method == "$/stream/accepted")
                        {
                            if (_accepted.Task.IsCompleted || !parameters.TryGetProperty("inputCredit", out var credits) ||
                                credits.ValueKind != JsonValueKind.Object || !Unique(credits) ||
                                credits.EnumerateObject().Count() != _slots.Count) throw Invalid();
                            foreach (var (name, initial) in _slots)
                                initial.Credit.Grant(Positive(credits, name));
                            _accepted.TrySetResult();
                            return;
                        }
                        if (!_accepted.Task.IsCompletedSuccessfully) throw Invalid();
                        var slot = Text(parameters, "slot");
                        if (slot == "$out" && Output is not null)
                            Output.Receive(method, parameters, _schema, _method.ResponseTypeIndex, _method.ResponseNullable);
                        else if (_slots.TryGetValue(slot, out var producer))
                        {
                            if (producer.Closed) return;
                            if (method == "$/stream/credit") producer.Credit.Grant(Positive(parameters, "credit"));
                            else if (method == "$/stream/stop")
                            {
                                producer.Closed = true;
                                stop = producer;
                            }
                            else throw Invalid();
                        }
                        else throw Invalid();
                    }
                    catch (Exception error) when (error is SharpLinkException or SemaphoreFullException)
                    {
                        // Fence queued writes and preserve the original failure before stopping
                        // uploads. The cancellation frame may itself be blocked on the writer.
                        _terminal = true;
                        Output?.Close(discard: false);
                        pending.Reply.TrySetException(error is SharpLinkException ? error : Invalid());
                        _stopping = StopAsync(_finished);
                    }
                }
                if (stop is not null) _ = StopAsync(stop.Stop);
            }

            internal void Reply(JsonElement result)
            {
                lock (_gate)
                {
                    if (_terminal) return;
                    _terminal = true;
                    try
                    {
                        if (!_accepted.Task.IsCompletedSuccessfully || _slots.Values.Any(slot => !slot.Closed)) throw InvalidReply();
                        if (Output is not null)
                        {
                            if (!Output.Complete || result.ValueKind != JsonValueKind.Object || !Unique(result) ||
                                Text(result, "call") != _name) throw InvalidReply();
                            RequireNumber(result, "count", Output.Count);
                        }
                        _pending!.Reply.TrySetResult(result.Clone());
                    }
                    catch (SharpLinkException error) { _pending!.Reply.TrySetException(error); }
                }
            }

            internal void Close()
            {
                lock (_gate) _terminal = true;
                if (_name.Length != 0) _session._outgoing.TryRemove(_name, out _);
                Output?.Close(discard: false);
                _ = DrainAsync();
            }

            private static async Task StopAsync(CancellationTokenSource source)
            {
                try { await source.CancelAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is ObjectDisposedException or AggregateException) { }
            }

            private async Task DrainAsync()
            {
                try
                {
                    await (_stopping ?? StopAsync(_finished)).ConfigureAwait(false);
                    if (_production is not null) await _production.ConfigureAwait(false);
                }
                finally
                {
                    foreach (var slot in _slots.Values)
                    {
                        slot.Credit.Dispose();
                        slot.Stop.Dispose();
                    }
                    _finished.Dispose();
                    _session.ReleasePeerCall(stream: true);
                }
            }
        }
    }
}
