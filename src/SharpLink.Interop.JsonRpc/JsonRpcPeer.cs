using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

/// <summary>Reverse requests to the bidirectional peer handling the current service call.</summary>
public sealed class JsonRpcPeer
{
    private static readonly AsyncLocal<Scope?> Active = new();
    private readonly Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<JsonElement>> _invoke;

    internal JsonRpcPeer(Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<JsonElement>> invoke)
        => _invoke = invoke;

    /// <summary>Gets the current WebSocket or standard I/O peer, or throws when no bidirectional call is active.</summary>
    public static JsonRpcPeer Current => Active.Value?.Peer
        ?? throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "No bidirectional JSON-RPC peer.");

    /// <summary>Sends an object or array of UTF-8 JSON parameters and awaits a detached JSON result.</summary>
    public ValueTask<JsonElement> InvokeAsync(string method, ReadOnlyMemory<byte> parameters = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!ReferenceEquals(Active.Value?.Peer, this))
            throw new InvalidOperationException("The JSON-RPC call is no longer active.");
        return _invoke(method, parameters, cancellationToken);
    }

    internal static bool IsHandling(IPeerSession target)
    {
        for (var scope = Active.Value; scope is not null; scope = scope.Previous)
            if (ReferenceEquals(scope.Session, target)) return true;
        return false;
    }

    internal static IDisposable Enter(JsonRpcPeer? peer, IPeerSession? session)
    {
        var scope = new Scope(Active.Value, peer, session);
        Active.Value = scope;
        return scope;
    }

    private sealed class Scope(Scope? previous, JsonRpcPeer? peer, IPeerSession? session) : IDisposable
    {
        internal Scope? Previous => previous;
        internal JsonRpcPeer? Peer { get; private set; } = peer;
        internal IPeerSession? Session { get; private set; } = session;

        public void Dispose()
        {
            Peer = null;
            Session = null;
            Active.Value = previous;
        }
    }
}

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        private sealed class Callback(RpcDeadline deadline, CancellationToken cancellation, ReverseStream? stream = null,
            OutgoingCall? outgoing = null)
            : IDisposable
        {
            internal TaskCompletionSource<JsonElement> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal ReverseStream? Stream => stream;
            internal OutgoingCall? Outgoing => outgoing;

            // Decide on arrival. The writer can still be flushing when a reply
            // arrives, so waiting with a token after SendAsync is too late.
            internal bool CanReceive => !cancellation.IsCancellationRequested && !deadline.IsExpired(TimeProvider.System);

            public void Dispose()
            {
                // A reply may race cancellation after the reader removed this ID.
                Reply.TrySetCanceled();
                _ = Reply.Task.Exception;
            }
        }

        private readonly ConcurrentDictionary<string, Callback> _pending = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private int _callbackCount;
        private CancellationToken _closed;
        private CancellationTokenSource? _lifetime;
        private CancellationToken _inputEnded;

        internal async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken token,
            Func<ReadOnlyMemory<byte>>? publish = null, OutputStream? item = null)
        {
            await _sendGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                _closed.ThrowIfCancellationRequested();
                if (publish is not null)
                {
                    data = publish();
                    if (data.IsEmpty) return; // The stream ended while credit was waiting to be sent.
                }
                // A single request may not interrupt a partially written frame. A stalled
                // transport, on the other hand, must terminate the whole session.
                using var write = CancellationTokenSource.CreateLinkedTokenSource(_closed);
                write.CancelAfter(Options.RequestTimeout);
                try { await WriteAsync(data, write.Token).ConfigureAwait(false); }
                catch
                {
                    if (!_closed.IsCancellationRequested && _lifetime is { } lifetime)
                        await lifetime.CancelAsync().ConfigureAwait(false);
                    throw;
                }
                // A cancelled call can start its terminal send while an item is still being
                // flushed. Commit the count before the next frame can observe it.
                item?.CommitItem();
            }
            finally
            {
                _writingCancellation = null;
                _sendGate.Release();
            }
        }

        private async ValueTask<JsonElement> InvokeCallbackAsync(string method, ReadOnlyMemory<byte> parameters,
            CancellationToken token, CancellationToken call)
        {
            if (parameters.Length > Options.MaxJsonPayloadBytes) throw Limit();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, call, _closed, _inputEnded);
            var deadline = RpcDeadline.Create(Options.RequestTimeout, TimeProvider.System);
            linked.CancelAfter(Options.RequestTimeout);
            var id = NextCallbackId();
            try
            {
                if (Interlocked.Increment(ref _callbackCount) > Options.MaxPendingCallbacks) throw Limit();
                var message = Message(Options.MaxJsonPayloadBytes, default, writer =>
                {
                    writer.WriteString("id", id);
                    writer.WriteString("method", method);
                    if (parameters.IsEmpty) return;
                    using var document = JsonDocument.Parse(parameters, new JsonDocumentOptions { MaxDepth = Options.MaxJsonDepth });
                    if (document.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) throw Invalid();
                    writer.WritePropertyName("params");
                    document.RootElement.WriteTo(writer);
                });
                using var pending = new Callback(deadline, linked.Token);
                _pending.TryAdd(id, pending);
                await SendAsync(message, linked.Token).ConfigureAwait(false);
                return await pending.Reply.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(id, out _);
                Interlocked.Decrement(ref _callbackCount);
            }
        }

        private bool TryCompleteCallback(JsonElement id, JsonElement request, out string? cancelStream)
        {
            cancelStream = null;
            if (id.ValueKind != JsonValueKind.String || id.GetString() is not { } key ||
                !key.StartsWith("s:", StringComparison.Ordinal)) return false;
            var success = request.TryGetProperty("result", out var result);
            var failed = request.TryGetProperty("error", out var error);
            lock (_peerGate)
            {
                if (!_pending.TryRemove(key, out var pending))
                {
                    // A cancelled opening still owns its ID for one reply. Do not let
                    // unsolicited, duplicate or malformed ACKs target another stream.
                    if (_openings is not null && _openings.Remove(key, out var expiry) &&
                        expiry.HasValue && !expiry.IsExpired(TimeProvider.System) && success && !failed &&
                        ReadStreamId(result) is { } streamId && !_incoming!.ContainsKey(streamId))
                        cancelStream = streamId;
                    return true;
                }
                if (pending.Stream is not null) _openings!.Remove(key);
                // A late ACK still identifies the stream to cancel. Keep its
                // route until cancellation is serialized with the writer, but
                // never accept late items, terminal values or errors.
                if (success && !failed && pending.Stream is { } stream)
                    stream.Open(result, pending);
                else if (pending.CanReceive)
                {
                    if (success && !failed && pending.Outgoing is { } outgoing) outgoing.Reply(result);
                    else if (success && !failed) pending.Reply.TrySetResult(result.Clone());
                    else pending.Reply.TrySetException(!success && failed ? CallbackError(error) : InvalidReply());
                }
                return true;
            }
        }

        private static SharpLinkException InvalidReply()
            => new(SharpLinkErrorCode.ProtocolViolation, "Invalid callback reply.");

        private static SharpLinkException CallbackError(JsonElement error)
        {
            if (error.ValueKind == JsonValueKind.Object && Unique(error) &&
                error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out var number) && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                var status = number switch
                {
                    -32700 or -32600 => SharpLinkErrorCode.ProtocolViolation,
                    -32603 => SharpLinkErrorCode.Internal,
                    -32601 => SharpLinkErrorCode.Unimplemented,
                    -32602 => SharpLinkErrorCode.InvalidArgument,
                    -32001 => SharpLinkErrorCode.Cancelled,
                    -32002 => SharpLinkErrorCode.DeadlineExceeded,
                    -32003 => SharpLinkErrorCode.Unavailable,
                    -32004 => SharpLinkErrorCode.ResourceExhausted,
                    -32005 => SharpLinkErrorCode.AuthenticationRejected,
                    -32006 => SharpLinkErrorCode.AuthenticationExpired,
                    -32007 => SharpLinkErrorCode.AuthorizationDenied,
                    _ => SharpLinkErrorCode.RemoteError
                };
                ushort detail = 0;
                if (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (!Unique(data)) return InvalidReply();
                    if (data.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                        && Enum.TryParse<SharpLinkErrorCode>(value.GetString(), out var reported)
                        && reported != SharpLinkErrorCode.Unknown && Enum.IsDefined(reported) && value.ValueEquals(reported.ToString())
                        && (JsonRpcErrorCodeMapper.ToJsonRpcCode(reported) == number ||
                            reported == SharpLinkErrorCode.ProtocolViolation && number == -32700))
                        status = reported;
                    if (data.TryGetProperty("detailCode", out var detailCode) && detailCode.ValueKind == JsonValueKind.Number)
                        detailCode.TryGetUInt16(out detail);
                }
                return new SharpLinkException(status, detail, "JSON-RPC peer rejected the callback.");
            }
            return InvalidReply();
        }

        internal async Task RunAsync(Func<CancellationToken, ValueTask<byte[]?>> read, CancellationToken cancellationToken,
            bool drainOnEof = false)
        {
            using var closed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var inputEnded = new CancellationTokenSource();
            _inputEnded = inputEnded.Token;
            _lifetime = closed;
            _closed = closed.Token;
            var workers = new List<Task>();
            try
            {
                Publish();
                while (await read(_closed).ConfigureAwait(false) is { } frame)
                {
                    for (var i = workers.Count - 1; i >= 0; i--)
                    {
                        if (!workers[i].IsCompleted) continue;
                        await workers[i].ConfigureAwait(false);
                        workers.RemoveAt(i);
                    }
                    // Never wait for a running user method on the read loop. At capacity the
                    // current frame can still supply callback replies, credit or cancellation.
                    // Acknowledged streams have their own cap and no longer occupy a request slot.
                    var controlsOnly = workers.Count >= (long)Options.MaxConcurrentRequests + Options.MaxActiveStreams;
                    var pending = DispatchAndReplyAsync(frame, closed, controlsOnly);
                    if (pending.IsCompleted || controlsOnly)
                        await pending.ConfigureAwait(false);
                    else
                        workers.Add(pending);
                }
                if (_peer is not null) BeginDrain();
                if (drainOnEof)
                {
                    // A local pipe may half-close after its final request. Finish ordinary replies,
                    // but a callback response or another stream credit can no longer arrive.
                    await inputEnded.CancelAsync().ConfigureAwait(false);
                    await Task.WhenAll(workers).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // A writer closed the session while the input side was still waiting.
            }
            finally
            {
                if (_peer is not null) BeginDrain();
                try { await closed.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    try { await Task.WhenAll(workers).ConfigureAwait(false); }
                    finally
                    {
                        await FinishAsync().ConfigureAwait(false);
                        await Owner.CloseSessionAsync(ConnectionId).ConfigureAwait(false);
                        _lifetime = null;
                        // A detached handler may still be unwinding a transport write.
                        await _sendGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        _sendGate.Dispose();
                    }
                }
            }
        }

        private async Task DispatchAndReplyAsync(byte[] message, CancellationTokenSource closed, bool controlsOnly)
        {
            var entered = _peer is not null && TryEnter();
            try
            {
                var response = await DispatchAsync(message, _closed, controlsOnly).ConfigureAwait(false);
                if (response is not null)
                    await SendAsync(response, _closed).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
            catch
            {
                await closed.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally { if (entered) Leave(); }
        }
    }
}
