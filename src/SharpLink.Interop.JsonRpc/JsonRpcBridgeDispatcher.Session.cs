using System.Runtime.CompilerServices;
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
        private readonly RpcDeadlineOrigin _deadlineOrigin = new(authentication, TimeProvider.System);
        private int _running;
        private int _streamCount;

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
                if (send is null || !TryCompleteCallback(id, request)) return InvalidRequest();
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
            NodeTelemetry.Scope? trace = null;
            SharpLinkException? failure = null;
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
                if (parameters.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.Undefined))
                    throw Invalid();
                var route = owner.CurrentCatalog.Resolve(method);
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

                // A local handler receives the calling session's scope. Explicit
                // forwarding grants the upstream its own identity, and in-process
                // HandleMessageAsync has no incoming transport identity.
                var deadline = RpcDeadline.Create(budget, TimeProvider.System);
                if (route?.Forwarded != true && !ReferenceEquals(this, owner._local))
                    deadline = deadline with { Origin = _deadlineOrigin };
                var snapshot = new SharpLinkCallContextSnapshot(connectionId, authentication,
                    deadline, TimeProvider.System, facts);
                call = new Call(snapshot, budget, transport, expiresFirst) { Notification = !hasId };
                if (key is not null && !_active.TryAdd(key, call))
                    throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Duplicate request ID.");

                // Register before waiting so a later control in this batch can cancel a queued call.
                if (batch is not null)
                    await batch.WaitAsync(call.Token).ConfigureAwait(false);
                counted = true;
                if (Interlocked.Increment(ref _running) > Options.MaxConcurrentRequests) throw Limit();
                call.ThrowIfCancellationRequested();
                if (meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("streams", out var descriptor))
                {
                    if (!hasId || batch is not null || !SupportsStreams || route is null) throw StreamingUnavailable();
                    incoming = OpenIncoming(route, call, descriptor, wrapped);
                    call.Stream = incoming;
                }
                else if (wrapped || route?.HasInputs == true || route?.HasOutput == true)
                    throw StreamingUnavailable();

                await owner.AdmitAsync(route, call, bytes).ConfigureAwait(false);
                call.ThrowIfCancellationRequested();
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
                    call.ThrowIfCancellationRequested();
                    return response;
                }
                if (route is null)
                    throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Unknown method.");

                // Publish the cancellation handle before yielding the reader to callback and control frames.
                if (send is not null)
                    await Task.Yield();
                call.ThrowIfCancellationRequested();
                var arguments = EncodeArguments(route, parameters);
                using var scope = JsonRpcPeer.Enter(send is null ? null : new JsonRpcPeer(
                    (callback, data, token) => InvokeCallbackAsync(callback, data, token, call.Token)), _peer);
                if (route.Acquire is { } acquire)
                {
                    // Only a mounted node enters local business admission. Forwarded
                    // calls already have their own native telemetry.
                    var invocation = SchemaChannelProjection.DescribeInvocation(route.Schema.ContractId, route.Method);
                    trace = NodeTelemetry.Begin(true, invocation,
                        ReferenceEquals(this, owner._local) ? null : PeerTransportRole.Listener);
                    await call.AcquireNodeLeaseAsync(acquire).ConfigureAwait(false);
                }
                call.ThrowIfCancellationRequested();
                if (incoming is not null)
                {
                    await incoming.AcceptAsync().ConfigureAwait(false);
                    Interlocked.Decrement(ref _running);
                    counted = false;
                    ReadOnlyMemory<byte> value;
                    try
                    {
                        call.ThrowIfCancellationRequested();
                        trace?.Failure?.Stage(RpcFailureStage.Execute, "application");
                        value = await call.ExecuteAsync(route, arguments, incoming.Output).ConfigureAwait(false);
                    }
                    catch (Exception) when (incoming.OneWay)
                    {
                        // The last input may have been accepted while the opening
                        // frame was flushing or the execution wait was being cancelled.
                        // A later timeout governs only the remaining physical work.
                        incoming.Finish();
                        if (!incoming.Received) throw;
                        value = default;
                    }
                    trace?.Failure?.Stage(RpcFailureStage.Stream);
                    var message = await incoming.SuccessAsync(id, value, transport).ConfigureAwait(false);
                    call.CompleteHealth(null);
                    return message;
                }
                trace?.Failure?.Stage(RpcFailureStage.Execute, "application");
                var result = await call.ExecuteAsync(route, arguments, null).ConfigureAwait(false);
                call.ThrowIfCancellationRequested();
                if (!hasId) return null;
                trace?.Failure?.Stage(RpcFailureStage.Encode);
                // A raw binary handler can return more bytes than the JSON result
                // needs. OneWay ignores the handler buffer and acknowledges with null.
                if (result.Length > Options.MaxJsonPayloadBytes && route.Kind == RpcMethodKind.Unary)
                    throw Limit();
                var reply = ResponseMessage(Options.MaxJsonPayloadBytes, id, route, result);
                call.CompleteHealth(null);
                return reply;
            }
            catch (Exception e)
            {
                call?.CompleteHealth(e);
                if (!hasId && trace is null) return null;
                // Telemetry needs only the error code. A notification has no error payload.
                var detailed = hasId && Options.EnableDetailedErrors;
                var interruption = incoming?.Finish();
                failure = interruption ?? call?.Map(e, detailed) ?? Failure(e, detailed);
                if (trace?.Failure is { } progress)
                    call?.TraceInterruption(progress, e, failure.Code, interruption is not null);
                return hasId ? Error(id, failure) : null;
            }
            finally
            {
                // The logical terminal can precede the end of a detached handler.
                trace?.Complete(failure);
                incoming?.Dispose();
                if (key is not null && call is not null)
                    _active.TryRemove(new KeyValuePair<string, Call>(key, call));
                call?.Dispose();
                if (counted) Interlocked.Decrement(ref _running);
                if (counted) batch?.Release();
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
            if (route.PositionalScalar)
            {
                if (parameters.ValueKind != JsonValueKind.Array || parameters.GetArrayLength() != 1) throw Invalid();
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
                    && _active.TryGetValue(key, out var target) && target.Cancellation.TryReserveStop())
                    target.Cancellation.PublishCancellation();
            }
        }
    }

    internal sealed class Call : IDisposable, IGatewayHealthObserver, ICallCancellationObserver
    {
        private readonly DeadlineCancellation _deadline;
        private DeadlineCancellation? _service;
        private readonly bool _expiresFirst;
        private Task? _execution;
        private ResponseMetadataSlot? _responseMetadata;
        internal AdmissionLease? Lease { private get; set; }
        internal AdmissionProgram? Program { private get; set; }
        internal AdmissionLease? SharedLease { private get; set; }
        internal Session.IncomingCall? Stream { get; set; }
        internal Session.IncomingCall? Upload => Stream is { InputCount: > 0 } upload ? upload : null;
        internal IAsyncDisposable? NodeLease { get; set; }
        internal bool Notification { get; init; }
        internal DeadlineCancellation Cancellation => _deadline;

        private static readonly object HealthClosed = new();
        private object? _health; // null, the admitted RolloutWindow, or HealthClosed

        // Once cancellation has been reserved, its first cause wins even if the
        // continuation resumes after the local deadline.
        private bool DeadlineExpired =>
            (!_deadline.IsSignalled && Context.LocalRpcDeadline.IsExpired(TimeProvider.System)) || _deadline.TimedOut;

        void IGatewayHealthObserver.AttachHealth(RolloutWindow sample)
        {
            // Only cancellation of the private wait can win before this handoff.
            // Use the winning cause, not the time at which late admission resumed.
            if (Interlocked.CompareExchange(ref _health, sample, null) == HealthClosed &&
                !_expiresFirst && DeadlineExpired)
                sample.Complete(null, Token, expired: true);
        }

        internal void CompleteHealth(Exception? failure)
        {
            if (Interlocked.Exchange(ref _health, HealthClosed) is not RolloutWindow sample) return;
            if (failure is TerminalWriteException) return; // A broken link is not a service sample.
            // A deadline during terminal writes or while a OneWay handler drains
            // must not turn a successful stream result into a failed sample.
            if (Stream is { } stream && (failure is null || stream.Received))
                sample.Complete(failure, default, expired: false);
            else if (!_expiresFirst && DeadlineExpired)
                sample.Complete(failure, Token, expired: true);
            else if (!_deadline.IsSignalled)
                sample.Complete(failure, Token, expired: false);
        }

        internal SharpLinkCallContextSnapshot Context { get; }
        internal CancellationToken Token { get; }

        internal Call(SharpLinkCallContextSnapshot context, TimeSpan budget, CancellationToken transport, bool expiresFirst)
        {
            Context = context;
            _expiresFirst = expiresFirst;
            _deadline = new(budget, TimeProvider.System, transport, separateWait: true, observer: this);
            Token = _deadline.Token;
        }

        // Publish the service's cancellation before releasing the private
        // terminal waiter. Application callbacks on either token run separately.
        void ICallCancellationObserver.OnCancellation(DeadlineCancellation reason)
            => Volatile.Read(ref _service)?.Stop();

        internal DeadlineCancellation BeginService()
        {
            var service = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, default);
            Interlocked.Exchange(ref _service, service);
            if (_deadline.IsSignalled) service.Stop();
            return service;
        }

        internal void EndService(DeadlineCancellation service)
        {
            // A concurrent parent may already have reserved cancellation, but
            // not yet notified the observer. Join its decision before releasing
            // the lease. A later cancellation no longer owns this service.
            Interlocked.Exchange(ref _service, null);
            if (_deadline.IsSignalled) service.Stop();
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

        // A node service factory can block synchronously. The physical task owns
        // any late lease until DrainAsync can return it after activation exits.
        internal Task AcquireNodeLeaseAsync(Func<Call, ValueTask<IAsyncDisposable>> acquire)
        {
            _execution = ActivateAsync();
            return _execution.WaitAsync(_deadline.WaitToken);

            async Task ActivateAsync()
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                ThrowIfCancellationRequested();
                NodeLease = await acquire(this).ConfigureAwait(false);
            }
        }

        // A handler can block before it returns a ValueTask. Transfer lease, health
        // and metadata ownership first, then let ExecuteAsync install its private
        // deadline wait independently of the physical execution.
        internal static ConfiguredTaskAwaitable YieldForExecution()
            => Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        internal ValueTask<ReadOnlyMemory<byte>> ExecuteAsync(Route route, ReadOnlyMemory<byte> arguments, OutputStream? stream)
        {
            var pending = route.Execute(this, arguments, stream);
            if (pending.IsCompletedSuccessfully) return pending;
            // Convert an IValueTaskSource only once. The transport may have to stop waiting
            // before the method returns, including methods that declare no CancellationToken.
            var execution = pending.AsTask();
            _execution = execution;
            if (Upload is { OneWay: true } upload)
                return upload.WaitForReceiptAsync(execution, _deadline.WaitToken);
            return new ValueTask<ReadOnlyMemory<byte>>(execution.WaitAsync(_deadline.WaitToken));
        }

        internal void ThrowIfCancellationRequested()
        {
            if (_deadline.IsSignalled) throw new OperationCanceledException(Token);
        }

        internal void Cancel() => _deadline.Stop();

        internal void TraceInterruption(RpcFailureTrace progress, Exception error, SharpLinkErrorCode code, bool streamInterrupted = false)
        {
            if (_deadline.IsSignalled && (streamInterrupted || error is OperationCanceledException ||
                error is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } && code == SharpLinkErrorCode.Cancelled))
                progress.Interrupted(code, _deadline.CallerCancellation.IsCancellationRequested);
        }

        internal SharpLinkException Map(Exception e, bool detailed)
        {
            if (e is not OperationCanceledException and not SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                return Failure(e, detailed);

            // The queue may observe expiry while handling a cancellation. Only
            // remap a framework admission rejection, never a service's own error.
            var admissionDeadline = e is SharpLinkException && (Lease is null || Program is not null && SharedLease is null);
            if (admissionDeadline && _deadline.IsSignalled && !_deadline.TimedOut)
                return new SharpLinkException(SharpLinkErrorCode.Cancelled, "Call cancelled.");

            // Admission can expire before the call timer fires. Once a timer or
            // cancellation has won, a later UTC expiry cannot replace its cause.
            var deadline = admissionDeadline || DeadlineExpired;
            if (deadline ? _expiresFirst : !_deadline.IsSignalled && Context.Authentication?.IsExpired() == true)
                return new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
            if (e is OperationCanceledException && deadline)
                return new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Deadline exceeded.");
            return Failure(e, detailed);
        }

        public void Dispose()
        {
            // A timed-out method may still be running when its response closes.
            _responseMetadata?.Close(null);
            if (_execution is { } pending && (!pending.IsCompleted || NodeLease is not null))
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
            try
            {
                await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                // Activation can finish after the terminal, or cancellation can win
                // before the generated route takes ownership of this lease.
                if (NodeLease is { } unused)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    await unused.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception) { /* The call already delivered its terminal outcome. */ }
            finally { Release(); }
        }

        private void Release()
        {
            Stream?.Release();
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
                writer.WriteString("call", streamId);
                writer.WriteString("slot", "$out");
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

    internal sealed class OutputStream(string id, JsonRpcBridgeOptions options, Route route,
        Session session, CancellationToken inputEnded, Session.StreamLimits limits, int initialCredit)
    {
        private long _sequence;
        internal int Limit => limits.ItemBytes;
        internal long Count => _sequence;
        internal SendCredit Credit { get; } = new(initialCredit, limits.Window);

        internal async ValueTask WaitForCreditAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Credit.TryReserve()) return;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, inputEnded);
            await Credit.ReserveAsync(wait.Token).ConfigureAwait(false);
        }

        internal ValueTask SendItemAsync(ReadOnlyMemory<byte> item, CancellationToken token)
            => session.SendAsync(ResponseMessage(options.MaxJsonPayloadBytes, default, route, item, id, _sequence, limits), token, item: this);

        internal void CommitItem() => _sequence++;
    }
}
