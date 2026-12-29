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

    internal static IDisposable Enter(JsonRpcPeer? peer)
    {
        var scope = new Scope(Active.Value, peer);
        Active.Value = scope;
        return scope;
    }

    private sealed class Scope(Scope? previous, JsonRpcPeer? peer) : IDisposable
    {
        internal JsonRpcPeer? Peer { get; private set; } = peer;

        public void Dispose()
        {
            Peer = null;
            Active.Value = previous;
        }
    }
}

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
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
                if (publish is not null) data = publish();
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
            finally { _sendGate.Release(); }
        }

        private async ValueTask<JsonElement> InvokeCallbackAsync(string method, ReadOnlyMemory<byte> parameters,
            CancellationToken token, CancellationToken call)
        {
            if (parameters.Length > Options.MaxJsonPayloadBytes) throw Limit();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, call, _closed, _inputEnded);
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
                var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending.TryAdd(id, pending);
                await SendAsync(message, linked.Token).ConfigureAwait(false);
                return await pending.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(id, out _);
                Interlocked.Decrement(ref _callbackCount);
            }
        }

        private bool TryCompleteCallback(JsonElement id, JsonElement request)
        {
            if (id.ValueKind != JsonValueKind.String
                || !id.GetString()!.StartsWith("s:", StringComparison.Ordinal)) return false;
            if (!_pending.TryGetValue(id.GetString()!, out var pending)) return true;

            var success = request.TryGetProperty("result", out var result);
            var failed = request.TryGetProperty("error", out var error);
            if (success && !failed)
                pending.TrySetResult(result.Clone());
            else if (!success && failed && error.ValueKind == JsonValueKind.Object && Unique(error) &&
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
                    if (!Unique(data))
                    {
                        pending.TrySetException(new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Ambiguous callback error."));
                        return true;
                    }
                    if (data.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                        && Enum.TryParse<SharpLinkErrorCode>(value.GetString(), out var reported)
                        && reported != SharpLinkErrorCode.Unknown && Enum.IsDefined(reported) && value.ValueEquals(reported.ToString())
                        && (JsonRpcErrorCodeMapper.ToJsonRpcCode(reported) == number ||
                            reported == SharpLinkErrorCode.ProtocolViolation && number == -32700))
                        status = reported;
                    if (data.TryGetProperty("detailCode", out var detailCode) && detailCode.ValueKind == JsonValueKind.Number)
                        detailCode.TryGetUInt16(out detail);
                }
                pending.TrySetException(new SharpLinkException(status, detail, "JSON-RPC peer rejected the callback."));
            }
            else pending.TrySetException(new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Invalid callback reply."));
            return true;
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
                try { await closed.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    try { await Task.WhenAll(workers).ConfigureAwait(false); }
                    finally
                    {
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
        }
    }
}
