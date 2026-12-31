using SharpLink.Runtime;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session(
        JsonRpcBridgeDispatcher owner,
        string connectionId,
        SharpLinkAuthenticationContext? authentication,
        bool trusted = false,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? send = null,
        SharpLinkMetadata? metadata = null,
        TimeSpan? timeout = null,
        Func<CancellationToken, Task>? closeOutput = null)
    {
        private readonly ConcurrentDictionary<string, Call> _active = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, OutputStream> _streams = new(StringComparer.Ordinal);
        private int _running;
        private int _streamCount;
        private long _streamSequence;

        private JsonRpcBridgeDispatcher Owner => owner;
        private string ConnectionId => connectionId;
        private Func<CancellationToken, Task>? CloseOutput => closeOutput;
        private static TimeSpan RemainingUntil(DateTimeOffset expires) => expires - DateTimeOffset.UtcNow;
        internal bool Trusted => trusted;
        internal bool SupportsStreams => send is not null;
        internal SharpLinkAuthenticationContext? Authentication => authentication;
        private JsonRpcBridgeOptions Options => owner._options;
        private string NextCallbackId() => owner.AllocateServerCallbackId();
        private ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => send!(bytes, token);

        internal async ValueTask<byte[]?> DispatchAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken,
            bool controlsOnly = false)
        {
            ObjectDisposedException.ThrowIf(owner._disposed != 0, owner);
            if (body.Length > Options.MaxJsonPayloadBytes) return Error(default, Limit());

            try
            {
                using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = Options.MaxJsonDepth });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Array)
                    return await SingleAsync(root, null, body.Length, cancellationToken, controlsOnly).ConfigureAwait(false);

                return await BatchAsync(root, cancellationToken, controlsOnly).ConfigureAwait(false);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or DecoderFallbackException)
            {
                return InvalidRequest(parse: true);
            }
            catch (SharpLinkException e)
            {
                return Error(default, Failure(e, Options.EnableDetailedErrors));
            }
        }

        private async ValueTask<byte[]?> SingleAsync(JsonElement request, SemaphoreSlim? batch, int bytes, CancellationToken transport,
            bool controlsOnly)
        {
            if (request.ValueKind != JsonValueKind.Object || !Unique(request)
                || !request.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String
                || !version.ValueEquals("2.0")) return InvalidRequest();

            var hasId = request.TryGetProperty("id", out var id);
            if (!request.TryGetProperty("method", out var name))
            {
                if (send is null || !TryCompleteCallback(id, request, out var cancelled)) return InvalidRequest();
                if (cancelled is not null)
                    await SendAsync(default, transport, () => PublishLateCancellation(cancelled)).ConfigureAwait(false);
                return null;
            }
            var key = hasId ? IdKey(id) : null;
            if (name.ValueKind != JsonValueKind.String || (hasId && key is null)
                || request.TryGetProperty("result", out _) || request.TryGetProperty("error", out _))
                return InvalidRequest();

            var method = name.GetString()!;
            request.TryGetProperty("params", out var parameters);
            if (!hasId && method.StartsWith("$/", StringComparison.Ordinal))
            {
                HandleControl(method, parameters);
                return null;
            }

            Call? call = null;
            IncomingCall? incoming = null;
            var counted = false;
            try
            {
                if (_draining) throw PeerUnavailable();
                if (controlsOnly) throw Limit();
                if (authentication?.IsExpired() == true)
                    throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
                var wrapped = method == "sharplink.stream.open";
                if (wrapped)
                {
                    if (parameters.ValueKind != JsonValueKind.Object || !Unique(parameters)) throw Invalid();
                    method = Text(parameters, "method");
                    var wrapper = parameters;
                    wrapper.TryGetProperty("params", out parameters);
                }
                if (!CheckPolicy(Options.Authorize, authentication, method))
                    throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Access denied.");

                var budget = timeout ?? Options.RequestTimeout;
                var facts = metadata;
                if (request.TryGetProperty("_meta", out var meta))
                    facts = ReadMetadata(meta, facts, ref budget, Options.MaxMetadataBytes);
                var route = owner.CurrentCatalog.Resolve(method);
                // Only explicit binary handlers with a scalar schema accept the raw wire value.
                if (parameters.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Undefined)
                    && route?.PositionalScalar != true)
                    throw Invalid();
                if (route?.Method.TimeoutTicks is long ticks && ticks > 0 && ticks < budget.Ticks)
                    budget = TimeSpan.FromTicks(ticks);
                var expiresFirst = false;
                if (authentication?.ExpiresAt is { } expires)
                {
                    var remaining = RemainingUntil(expires);
                    if (remaining <= budget)
                    {
                        expiresFirst = true;
                        budget = remaining;
                    }
                }
                if (budget <= TimeSpan.Zero)
                    throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");

                var snapshot = new SharpLinkCallContextSnapshot(connectionId, authentication,
                    RpcDeadline.Create(budget, TimeProvider.System), TimeProvider.System, facts);
                call = new Call(snapshot, budget, transport, expiresFirst) { Notification = !hasId };
                if (key is not null && !_active.TryAdd(key, call))
                    throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Duplicate request ID.");

                // Register before waiting so a later control in this batch can cancel a queued call.
                if (batch is not null)
                    await batch.WaitAsync(call.Token).ConfigureAwait(false);
                counted = true;
                if (Interlocked.Increment(ref _running) > Options.MaxConcurrentRequests) throw Limit();
                call.Token.ThrowIfCancellationRequested();
                if (meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("streams", out var descriptor))
                {
                    if (!hasId || batch is not null || !SupportsStreams || route is null) throw StreamingUnavailable();
                    incoming = OpenIncoming(route, call, descriptor, wrapped);
                    if (route.HasInputs) call.Upload = incoming;
                }
                else if (wrapped || route?.HasInputs == true || route?.HasOutput == true && NegotiatedStreams)
                    throw StreamingUnavailable();

                await owner.AdmitAsync(route, call, bytes).ConfigureAwait(false);
                call.Token.ThrowIfCancellationRequested();
                if (method == "sharplink.capabilities")
                {
                    if (!hasId || batch is not null) throw StreamingUnavailable();
                    return Negotiate(id, parameters);
                }
                if (method is "sharplink.schema.get" or "sharplink.schema.list" or "sharplink.schema.methods")
                {
                    if (!hasId) return null;
                    var response = owner.Discover(this, method, id, parameters);
                    // Visibility policies run synchronously and may outlive the original identity.
                    if (authentication?.IsExpired() == true)
                        throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
                    call.Token.ThrowIfCancellationRequested();
                    return response;
                }
                if (route is null)
                    throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Unknown method.");

                // Publish the cancellation handle before yielding the reader to callback and control frames.
                if (send is not null)
                    await Task.Yield();
                call.Token.ThrowIfCancellationRequested();
                var arguments = EncodeArguments(route, parameters);
                using var scope = JsonRpcPeer.Enter(send is null ? null : new JsonRpcPeer(
                    (callback, data, token) => InvokeCallbackAsync(callback, data, token, call.Token)), _peer);
                if (route.Acquire is not null)
                    call.NodeLease = await route.Acquire(call).ConfigureAwait(false);
                call.Token.ThrowIfCancellationRequested();
                if (incoming is not null)
                {
                    await incoming.AcceptAsync().ConfigureAwait(false);
                    Interlocked.Decrement(ref _running);
                    counted = false;
                    call.Token.ThrowIfCancellationRequested();
                    var value = await call.ExecuteAsync(route, arguments, incoming.Output).ConfigureAwait(false);
                    var message = await incoming.SuccessAsync(id, value).ConfigureAwait(false);
                    call.CompleteHealth(null);
                    return message;
                }
                if (route.Kind == RpcMethodKind.ServerStreaming)
                {
                    if (!hasId) return null;
                    if (send is null || batch is not null)
                        throw new SharpLinkException(SharpLinkErrorCode.Unimplemented,
                            "Streaming requires an individual bidirectional request.");
                    await RunStreamAsync(key!, id, route, arguments, call, transport).ConfigureAwait(false);
                    return null;
                }

                var result = await call.ExecuteAsync(route, arguments, null).ConfigureAwait(false);
                call.Token.ThrowIfCancellationRequested();
                if (!hasId) return null;
                // A raw binary handler can return more bytes than the JSON result
                // needs. OneWay ignores the handler buffer and acknowledges with null.
                if (result.Length > Options.MaxJsonPayloadBytes && route.Kind == RpcMethodKind.Unary)
                    throw Limit();
                var reply = ResponseMessage(Options.MaxJsonPayloadBytes, id, route, result);
                call.CompleteHealth(null);
                return reply;
            }
            catch (Exception e) when (call?.StreamAcknowledged != true)
            {
                call?.CompleteHealth(e);
                return hasId ? Error(id, incoming?.Finish() ?? call?.Map(e, Options.EnableDetailedErrors)
                    ?? Failure(e, Options.EnableDetailedErrors)) : null;
            }
            finally
            {
                incoming?.Dispose();
                if (key is not null && call is not null)
                    _active.TryRemove(new KeyValuePair<string, Call>(key, call));
                // Publishing the acknowledgement transfers call ownership to RunStreamAsync.
                if (call?.StreamAcknowledged != true)
                {
                    call?.Dispose();
                    if (counted) Interlocked.Decrement(ref _running);
                }
                if (counted) batch?.Release();
                if (call?.NodeLease is { } unusedLease)
                    await unusedLease.DisposeAsync().ConfigureAwait(false);
            }
        }

        private ReadOnlyMemory<byte> EncodeArguments(Route route, JsonElement parameters)
        {
            if (route.Method.RequestTypeIndex < 0)
            {
                if (EmptyParameters(parameters)) return default;
                throw Invalid();
            }
            if (parameters.ValueKind == JsonValueKind.Undefined) throw Invalid();
            if (route.PositionalScalar && parameters.ValueKind == JsonValueKind.Array)
            {
                if (parameters.GetArrayLength() != 1) throw Invalid();
                parameters = parameters[0];
            }
            using var buffer = new BoundedWriter(Options.MaxJsonPayloadBytes);
            try
            {
                StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(
                    Encoding.UTF8.GetBytes(parameters.GetRawText()), route.Schema, route.Method.RequestTypeIndex,
                    buffer, Options.MaxJsonDepth);
                return buffer.WrittenMemory;
            }
            catch (SharpLinkException e) when (e.Code != SharpLinkErrorCode.ResourceExhausted)
            {
                throw Invalid();
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or
                ArgumentException or OverflowException)
            {
                throw Invalid();
            }
        }

        private void HandleControl(string method, JsonElement parameters)
        {
            if (parameters.ValueKind != JsonValueKind.Object) return;
            if (method.StartsWith("$/stream/", StringComparison.Ordinal) &&
                parameters.TryGetProperty("call", out var reference) && reference.ValueKind == JsonValueKind.String)
            {
                var name = reference.GetString()!;
                if (_uploads.TryGetValue(name, out var upload)) upload.Control(method, parameters);
                else if (_outgoing.TryGetValue(name, out var reverse)) reverse.Control(method, parameters);
                return;
            }
            if (!Unique(parameters)) return;
            if (method == "$/cancelRequest")
            {
                if (parameters.TryGetProperty("id", out var id) && IdKey(id) is { } key
                    && _active.TryGetValue(key, out var target))
                    target.CancelRequest();
                return;
            }
            if (!parameters.TryGetProperty("streamId", out var streamId) || streamId.ValueKind != JsonValueKind.String
                || streamId.GetString() is not { } keyId) return;
            if (method is "$/stream/item" or "$/stream/complete")
            {
                if (_incoming is not null && _incoming.TryGetValue(keyId, out var incoming)) incoming.Accept(method, parameters);
                return;
            }
            if (!_streams.TryGetValue(keyId, out var stream)) return;
            if (method == "$/stream/cancel")
                stream.Call.Cancel();
            else if (method == "$/stream/credit" && parameters.TryGetProperty("credit", out var count)
                && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var credit) && credit > 0)
            {
                try { stream.Credit.Release(credit); }
                catch (SemaphoreFullException) { stream.Call.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task RunStreamAsync(string key, JsonElement id, Route route, ReadOnlyMemory<byte> request, Call call,
            CancellationToken transport)
        {
            var streamId = $"st:{Interlocked.Increment(ref _streamSequence)}";
            var stream = new OutputStream(call, streamId, Options, route, this, _inputEnded);
            SharpLinkException? failure = null;
            try
            {
                call.Credit = stream.Credit;
                if (Interlocked.Increment(ref _streamCount) > Options.MaxActiveStreams) throw Limit();
                _streams.TryAdd(streamId, stream);
                var ack = Message(Options.MaxJsonPayloadBytes, id, writer =>
                {
                    writer.WriteStartObject("result");
                    writer.WriteString("streamId", streamId);
                    writer.WriteEndObject();
                });
                await SendAsync(default, call.Token, () =>
                {
                    // Transfer ownership immediately before publishing the acknowledgement.
                    // A racing cancelRequest that already read the old entry must not cancel the stream.
                    call.AcknowledgeStream();
                    _active.TryRemove(new KeyValuePair<string, Call>(key, call));
                    Interlocked.Decrement(ref _running);
                    return ack;
                }).ConfigureAwait(false);
                try
                {
                    call.Token.ThrowIfCancellationRequested();
                    await call.ExecuteAsync(route, request, stream).ConfigureAwait(false);
                    call.Token.ThrowIfCancellationRequested();
                }
                catch (Exception e) { failure = call.Map(e, Options.EnableDetailedErrors); }
            }
            finally
            {
                _streams.TryRemove(streamId, out _);
                Interlocked.Decrement(ref _streamCount);
                // The peer can submit more work as soon as it reads the terminal frame, even
                // before our flush returns. Dispose keeps admission for detached work until it drains.
                if (call.StreamAcknowledged)
                {
                    call.CompleteHealth(failure);
                    call.Dispose();
                }
            }
            await stream.CompleteAsync(failure, transport).ConfigureAwait(false);
        }
    }

    internal sealed class Call : IDisposable
    {
        private readonly CancellationTokenSource _deadline;
        private readonly CancellationTokenSource _source;
        private readonly bool _expiresFirst;
        private Task<ReadOnlyMemory<byte>>? _execution;
        private ResponseMetadataSlot? _responseMetadata;
        internal AdmissionLease? Lease { private get; set; }
        internal AdmissionProgram? Program { private get; set; }
        internal AdmissionLease? SharedLease { private get; set; }
        internal SemaphoreSlim? Credit { private get; set; }
        internal Session.IncomingCall? Upload { get; set; }
        internal IAsyncDisposable? NodeLease { get; set; }
        internal bool Notification { get; init; }
        internal CancellationTokenSource Cancellation => _source;
        internal RolloutWindow? Health { get; set; }
        internal void CompleteHealth(Exception? failure)
        {
            if (Health is not { } sample) return;
            Health = null;
            var expired = !_expiresFirst && (_deadline.IsCancellationRequested || Context.LocalRpcDeadline.IsExpired(TimeProvider.System));
            sample.Complete(failure, Token, expired);
        }

        private const int Cancelled = 1;
        private const int Acknowledged = 2;
        private int _requestState;
        internal bool StreamAcknowledged => Volatile.Read(ref _requestState) == Acknowledged;
        internal SharpLinkCallContextSnapshot Context { get; }
        internal CancellationToken Token { get; }

        internal Call(SharpLinkCallContextSnapshot context, TimeSpan budget, CancellationToken transport, bool expiresFirst)
        {
            Context = context;
            _expiresFirst = expiresFirst;
            _deadline = new CancellationTokenSource(budget);
            _source = CancellationTokenSource.CreateLinkedTokenSource(transport, _deadline.Token);
            Token = _source.Token;
        }

        internal RpcGeneratedEntryDeadline CreateGeneratedEntry(in RpcGeneratedPreparedMethod method, int metadataLimit)
        {
            var entry = new RpcGeneratedEntryDeadline(Context, default);
            if (!method.UsesCallContextValue || method.Descriptor.Kind == RpcMethodKind.OneWay)
                return entry;

            // Match native validation without forwarding private response metadata
            // to a JSON peer. A retained context holds only this detached slot.
            var slot = new ResponseMetadataSlot(metadataLimit, encode: false);
            slot.Open(method.Descriptor.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming);
            _responseMetadata = slot;
            return entry.WithResponseWriter(slot, slot.Generation);
        }

        internal ValueTask<ReadOnlyMemory<byte>> ExecuteAsync(Route route, ReadOnlyMemory<byte> arguments, OutputStream? stream)
        {
            var pending = route.Execute(this, arguments, stream);
            if (pending.IsCompletedSuccessfully) return pending;
            // Convert an IValueTaskSource only once. The transport may have to stop waiting
            // before the method returns, including methods that declare no CancellationToken.
            _execution = pending.AsTask();
            return new ValueTask<ReadOnlyMemory<byte>>(_execution.WaitAsync(Token));
        }

        internal void CancelRequest()
        {
            if (Interlocked.CompareExchange(ref _requestState, Cancelled, 0) == 0) Cancel();
        }

        internal void AcknowledgeStream()
        {
            if (Interlocked.CompareExchange(ref _requestState, Acknowledged, 0) != 0)
                throw new OperationCanceledException(Token);
        }

        internal void Cancel()
        {
            try { _source.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
        }

        internal SharpLinkException Map(Exception e, bool detailed)
        {
            // Admission uses its own timer for the same deadline. Its rejection can arrive
            // before the call timer fires. Keep a service's own DeadlineExceeded distinct.
            var admissionDeadline = (Lease is null || Program is not null && SharedLease is null) &&
                e is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded };
            var deadline = admissionDeadline || _deadline.IsCancellationRequested ||
                Context.LocalRpcDeadline.IsExpired(TimeProvider.System);
            if (e is OperationCanceledException or SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }
                && (_expiresFirst && deadline || Context.Authentication?.IsExpired() == true))
                return new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
            if (e is OperationCanceledException && deadline)
                return new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Deadline exceeded.");
            return Failure(e, detailed);
        }

        public void Dispose()
        {
            // A timed-out method may still be running when its response closes.
            _responseMetadata?.Close(null);
            if (_execution is { IsCompleted: false } pending)
            {
                _ = DrainAsync(pending);
                return;
            }
            // WaitAsync can lose the race to cancellation just as the original task faults.
            _ = _execution?.Exception;
            Release();
        }

        private async Task DrainAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception) { /* The call already delivered its terminal outcome. */ }
            finally { Release(); }
        }

        private void Release()
        {
            Credit?.Dispose();
            _source.Dispose();
            _deadline.Dispose();
            // Release the server permit before its generation. The gateway runtime stays
            // alive until the final local lease drains, including detached execution.
            try { SharedLease?.Dispose(); }
            finally
            {
                try { Program?.ReleaseUse(); }
                finally { Lease?.Dispose(); }
            }
        }
    }

    private static SharpLinkException UnexpectedNullResponse()
        => new(SharpLinkErrorCode.DataLoss, "A non-nullable RPC response was null.");

    private static byte[] ResponseMessage(int limit, JsonElement id, Route route, ReadOnlyMemory<byte> payload,
        string? streamId = null, long sequence = 0, Session.StreamLimits? limits = null)
    {
        // A binary handler or forwarding channel returns bytes even for an encoded null.
        // Check only the root value emitted by the transcoder before publishing
        // the frame. This shares the envelope buffer and leaves nested nulls to the schema.
        long start = 0, length = 0;
        var message = Message(limit, id, writer =>
        {
            if (streamId is not null)
            {
                writer.WriteString("method", "$/stream/item");
                writer.WriteStartObject("params");
                if (limits is null) writer.WriteString("streamId", streamId);
                else
                {
                    writer.WriteString("call", streamId);
                    writer.WriteString("slot", "$out");
                }
                writer.WriteNumber("seq", sequence);
                writer.WritePropertyName("data");
            }
            else writer.WritePropertyName("result");

            if (route.Method.ResponseTypeIndex < 0)
                writer.WriteNullValue();
            else
            {
                start = writer.BytesCommitted + writer.BytesPending;
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(
                    payload.Span, route.Schema, route.Method.ResponseTypeIndex, writer);
                length = writer.BytesCommitted + writer.BytesPending - start;
            }
            if (streamId is not null) writer.WriteEndObject();
        });
        if (limits is not null && (length > limits.ItemBytes || payload.Length > limits.ItemBytes)) throw Limit();
        if (!route.Method.ResponseNullable && message.AsSpan((int)start, (int)length).SequenceEqual("null"u8))
            throw UnexpectedNullResponse();
        return message;
    }

    internal sealed class OutputStream(Call call, string id, JsonRpcBridgeOptions options, Route route,
        Session session, CancellationToken inputEnded, Session.StreamLimits? limits = null, int initialCredit = 0)
    {
        private long _sequence;
        internal Call Call => call;
        internal int Limit => limits?.ItemBytes ?? options.MaxJsonPayloadBytes;
        internal long Count => _sequence;
        internal SemaphoreSlim Credit { get; } = limits is null ? new(options.StreamWindow, options.StreamWindow)
            : new(initialCredit, limits.Window);

        internal async ValueTask WaitForCreditAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Credit.Wait(0)) return;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, inputEnded);
            await Credit.WaitAsync(wait.Token).ConfigureAwait(false);
        }

        internal ValueTask SendItemAsync(ReadOnlyMemory<byte> item, CancellationToken token)
            => session.SendAsync(ResponseMessage(options.MaxJsonPayloadBytes, default, route, item, id, _sequence, limits), token, item: this);

        internal void CommitItem() => _sequence++;

        internal ValueTask CompleteAsync(SharpLinkException? failure, CancellationToken token)
            => session.SendAsync(default, token, () => Message(Math.Max(ErrorCapacity, Limit), default, writer =>
            {
                writer.WriteString("method", "$/stream/complete");
                writer.WriteStartObject("params");
                writer.WriteString("streamId", id);
                writer.WriteNumber("count", _sequence);
                if (failure is not null) WriteError(writer, failure);
                writer.WriteEndObject();
            }));
    }
}
