using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    internal sealed partial class Session
    {
        // The generated proxy retains only the detachable peer handle, never a WebSocket or pipe.
        private sealed class PeerChannel(Peer peer, PeerContract contract, IRpcRuntimeContext runtime) : IRpcContractChannel
        {
            public IRpcRuntimeContext RuntimeContext => runtime;

            public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                peer.RequireActive().RequirePermission(contract);
                return default;
            }

            public ValueTask<TResponse> InvokeUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
                in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
                SharpLinkMetadata? metadata, CancellationToken cancellationToken = default,
                SharpLinkParentDeadline parentDeadline = default)
                => UnaryAsync(method, request, requestCodec, responseCodec, metadata, cancellationToken, parentDeadline);

            public ValueTask<TResponse> InvokeChildUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
                in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
                in SharpLinkCallContextValue parent, SharpLinkMetadata? metadata = null,
                CancellationToken cancellationToken = default)
                => UnaryAsync(method, request, requestCodec, responseCodec, metadata, cancellationToken, parent.ParentDeadline);

            private async ValueTask<TResponse> UnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
                TRequest request, IRpcCodec<TRequest> encoder, IRpcCodec<TResponse> decoder,
                SharpLinkMetadata? metadata, CancellationToken token, SharpLinkParentDeadline parent)
            {
                var session = peer.RequireActive();
                var schema = Method(method);
                var value = await session.InvokePeerAsync(contract, schema, method, request, encoder, metadata,
                    token, parent).ConfigureAwait(false);
                return session.Decode(contract, schema, value, decoder);
            }

            public ValueTask InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method,
                in TRequest request, IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
                CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
                where TStreams : struct, IRpcClientStreamWriter
                => NotifyAsync(method, request, requestCodec, metadata, cancellationToken, parentDeadline);

            private async ValueTask NotifyAsync<TRequest>(RpcMethodDescriptor method, TRequest request,
                IRpcCodec<TRequest> encoder, SharpLinkMetadata? metadata, CancellationToken token, SharpLinkParentDeadline parent)
            {
                await peer.RequireActive().InvokePeerAsync(contract, Method(method), method, request, encoder,
                    metadata, token, parent).ConfigureAwait(false);
            }

            public IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
                in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
                SharpLinkMetadata? metadata, CancellationToken cancellationToken = default,
                SharpLinkParentDeadline parentDeadline = default)
                => StreamAsync(method, request, requestCodec, responseCodec, metadata, parentDeadline, cancellationToken);

            private async IAsyncEnumerable<TResponse> StreamAsync<TRequest, TResponse>(RpcMethodDescriptor method,
                TRequest request, IRpcCodec<TRequest> encoder, IRpcCodec<TResponse> decoder, SharpLinkMetadata? metadata,
                SharpLinkParentDeadline parent, [EnumeratorCancellation] CancellationToken token)
            {
                var session = peer.RequireActive();
                var schema = Method(method);
                using var reader = CancellationTokenSource.CreateLinkedTokenSource(token);
                var stream = new ReverseStream(session);
                // The producer owns all transport leases. Its timer and disconnect cleanup
                // keep running even while the consumer has suspended after a yield.
                var producer = ProduceAsync();
                try
                {
                    await foreach (var value in stream.Items.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        if (session.Authentication!.IsExpired())
                            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
                        yield return session.Decode(contract, schema, value, decoder);
                        await stream.CreditAsync(token).ConfigureAwait(false);
                    }
                    (await producer.ConfigureAwait(false))?.Throw();
                }
                finally
                {
                    await reader.CancelAsync().ConfigureAwait(false);
                    await producer.ConfigureAwait(false);
                }

                async Task<ExceptionDispatchInfo?> ProduceAsync()
                {
                    try
                    {
                        await session.InvokePeerAsync(contract, schema, method, request, encoder, metadata,
                            reader.Token, parent, stream).ConfigureAwait(false);
                        return null;
                    }
                    // An abandoned enumerator must not leak an unobserved producer fault.
                    catch (Exception failure) { return ExceptionDispatchInfo.Capture(failure); }
                    finally { stream.Items.Writer.TryComplete(); }
                }
            }

            private SchemaMethodDescriptor Method(RpcMethodDescriptor method)
                => method.HasClientStreams ? throw Unsupported() :
                    contract.Schema.Methods.Single(item => item.MethodId == method.MethodId);

            private static SharpLinkException Unsupported()
                => new(SharpLinkErrorCode.Unimplemented, "JSON-RPC peer calls do not support client streams.");

            public ValueTask<TResponse> InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(
                RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
                IRpcCodec<TResponse> responseCodec, in TStreams streams, SharpLinkMetadata? metadata,
                CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
                where TStreams : struct, IRpcClientStreamWriter => throw Unsupported();

            public IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(
                RpcMethodDescriptor method, in TRequest request, IRpcCodec<TRequest> requestCodec,
                IRpcCodec<TResponse> responseCodec, in TStreams streams, SharpLinkMetadata? metadata,
                CancellationToken cancellationToken = default, SharpLinkParentDeadline parentDeadline = default)
                where TStreams : struct, IRpcClientStreamWriter => throw Unsupported();
        }

        private T Decode<T>(PeerContract contract, SchemaMethodDescriptor method, JsonElement result, IRpcCodec<T> codec)
        {
            if (method.ResponseTypeIndex < 0) return default!;
            if (!method.ResponseNullable && result.ValueKind == JsonValueKind.Null)
                throw UnexpectedNullResponse();
            using var binary = new BoundedWriter(Options.MaxJsonPayloadBytes);
            try
            {
                StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(Encoding.UTF8.GetBytes(result.GetRawText()),
                    contract.Schema, method.ResponseTypeIndex, binary, Options.MaxJsonDepth);
                var value = codec.Deserialize(new ReadOnlySequence<byte>(binary.WrittenMemory));
                if (!method.ResponseNullable && default(T) is null && value is null)
                    throw UnexpectedNullResponse();
                return value!;
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument)
            {
                throw InvalidReply();
            }
        }

        private async ValueTask<JsonElement> InvokePeerAsync<T>(PeerContract contract, SchemaMethodDescriptor schema,
            RpcMethodDescriptor method, T request, IRpcCodec<T> codec, SharpLinkMetadata? metadata,
            CancellationToken token, SharpLinkParentDeadline parent, ReverseStream? stream = null)
        {
            token.ThrowIfCancellationRequested();
            if (!TryEnter()) throw PeerUnavailable();
            var id = method.Kind == RpcMethodKind.OneWay ? null : NextCallbackId();
            var callbacks = Interlocked.Increment(ref _callbackCount);
            var streams = stream is null ? 0 : Interlocked.Increment(ref _streamCount);
            try
            {
                if (callbacks > Options.MaxPendingCallbacks || streams > Options.MaxActiveStreams) throw Limit();
                RequirePermission(contract);
                var budget = Options.RequestTimeout;
                if (method.MethodTimeout is { } value && value > TimeSpan.Zero && value < budget) budget = value;
                if (parent.Clock is { } clock)
                {
                    var remaining = parent.Deadline.GetRemaining(clock);
                    if (remaining < budget) budget = remaining;
                }
                if (budget <= TimeSpan.Zero) throw Deadline();
                var validity = Authentication!.ExpiresAt is { } expires ? RemainingUntil(expires) : TimeSpan.MaxValue;
                if (validity <= TimeSpan.Zero) throw Expired();
                var expiresFirst = validity <= budget;
                if (expiresFirst) budget = validity;
                var deadline = RpcDeadline.Create(budget, TimeProvider.System);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _closed, _inputEnded);
                linked.CancelAfter(budget);
                using var binary = new BoundedWriter(Options.MaxJsonPayloadBytes);
                if (schema.RequestTypeIndex >= 0) codec.Serialize(request, binary);
                using var pending = new Callback(stream);
                var sent = false;
                try
                {
                    await SendAsync(default, linked.Token, () =>
                    {
                        // Recheck permissions, expiry and parent budget after waiting for the writer.
                        RequirePermission(contract);
                        var remaining = deadline.GetRemaining(TimeProvider.System);
                        if (remaining <= TimeSpan.Zero) throw expiresFirst ? Expired() : Deadline();
                        var message = EncodeCallback(id, contract, schema, binary.WrittenMemory, metadata, remaining);
                        linked.Token.ThrowIfCancellationRequested();
                        if (id is not null) PublishCallback(id, pending);
                        return message;
                    }).ConfigureAwait(false);
                    if (id is null) return default;
                    sent = true;
                    var reply = await pending.Reply.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                    if (Authentication.IsExpired()) throw Expired();
                    return reply;
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    if (sent && !pending.Reply.Task.IsCompleted &&
                        !_closed.IsCancellationRequested && !_inputEnded.IsCancellationRequested)
                        await CancelCallbackAsync(id!, stream).ConfigureAwait(false);
                    if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                    if (_closed.IsCancellationRequested || _inputEnded.IsCancellationRequested) throw PeerUnavailable();
                    throw expiresFirst ? Expired() : Deadline();
                }
                finally
                {
                    if (id is not null) RetireCallback(id, stream);
                }
            }
            finally
            {
                if (stream is not null) Interlocked.Decrement(ref _streamCount);
                Interlocked.Decrement(ref _callbackCount);
                Leave();
            }

            static SharpLinkException Expired()
                => new(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
            static SharpLinkException Deadline()
                => new(SharpLinkErrorCode.DeadlineExceeded, "Peer call deadline exceeded.");
        }

        private byte[] EncodeCallback(string? id, PeerContract contract, SchemaMethodDescriptor schema,
            ReadOnlyMemory<byte> request, SharpLinkMetadata? metadata, TimeSpan remaining)
            => Message(Options.MaxJsonPayloadBytes, default, writer =>
            {
                if (id is not null) writer.WriteString("id", id);
                writer.WriteString("method", $"{contract.Name}.{schema.Name}");
                writer.WritePropertyName("params");
                if (schema.RequestTypeIndex < 0)
                {
                    writer.WriteStartObject();
                    writer.WriteEndObject();
                }
                else StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(request.Span, contract.Schema,
                    schema.RequestTypeIndex, writer);
                writer.WriteStartObject("_meta");
                writer.WriteNumber("timeoutMs", (int)Math.Ceiling(remaining.TotalMilliseconds));
                if (metadata is { Count: > 0 })
                {
                    var entries = metadata.Select(pair => new KeyValuePair<string, string>(
                        pair.Key.ToLowerInvariant(), pair.Value)).ToList();
                    _ = Metadata(entries, Options.MaxMetadataBytes);
                    foreach (var (key, value) in entries)
                        writer.WriteString(HeaderPrefix + key, value);
                }
                writer.WriteEndObject();
            });
    }
}
