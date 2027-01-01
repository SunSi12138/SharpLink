using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient.Emit;

/// <summary>
/// Compiles a single discovered contract for unary, one-way and streaming calls on a JIT runtime.
/// The caller retains ownership of the underlying native client.
/// </summary>
public sealed class SharpLinkEmitClient : IDynamicExecution
{
    private sealed class State : IStreamLifetime
    {
        private readonly AssemblyLoadContext _context;
        private int _leases = 1;
        internal readonly SharpLinkDynamicClient Client;
        internal readonly Codec?[] Codecs;
        private readonly Dictionary<string, RequestCodec> _methods = new(StringComparer.Ordinal);

        internal State(SharpLinkDynamicClient client, AssemblyLoadContext context, Codec?[] codecs,
            IEnumerable<string> methods)
        {
            (Client, _context, Codecs) = (client, context, codecs);
            foreach (var name in methods)
            {
                var schema = client.Lookup(name);
                var request = schema.RequestTypeIndex < 0 ? Codec.Empty : At(this, schema.RequestTypeIndex);
                _methods.Add(name, new(request, this, schema.Streams?.Select(f => (IRpcCodec<object?>)
                    new StreamItem(At(this, f.TypeIndex), f.IsNullable)).ToArray() ?? []));
            }
        }

        internal RequestCodec Method(string name)
            => _methods.TryGetValue(name, out var method) ? method :
                throw new NotSupportedException("Method outside this Emit plan.");

        public void Retain()
        {
            int current;
            do
            {
                current = Volatile.Read(ref _leases);
                if (current == 0) throw new ObjectDisposedException(nameof(SharpLinkEmitClient));
            } while (Interlocked.CompareExchange(ref _leases, current + 1, current) != current);
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _leases) == 0) _context.Unload();
        }
    }

    // A scalar call can return cancellation before its interceptor exits.
    // Keep the plan alive for the actual chain, including a delayed next.
    private sealed class RequestCodec(Codec codec, State state, IRpcCodec<object?>[] inputs)
        : IRpcCodec<object?>, IRpcGeneratedUnaryClientRequest<object?>
    {
        internal Codec Payload => codec;
        internal IRpcCodec<object?>[] Inputs => inputs;
        public void Serialize(in object? value, IBufferWriter<byte> buffer) => codec.Serialize(value, buffer);
        public object? Deserialize(in ReadOnlySequence<byte> buffer) => codec.Deserialize(buffer);

        public async ValueTask<TResponse> InterceptAsync<TResponse, TTerminal>(RpcGeneratedUnaryInterceptors chain,
            object? request, SharpLinkUnaryCallContext context, TTerminal terminal)
            where TTerminal : struct, IRpcGeneratedUnaryTerminal<object?, TResponse>
        {
            state.Retain();
            try
            {
                return await chain.InvokeAsync<object?, TResponse, TTerminal>(request, context, terminal)
                    .ConfigureAwait(false);
            }
            finally { state.Release(); }
        }
    }

    private sealed class StreamItem(Codec codec, bool nullable) : IRpcCodec<object?>, IStreamItemProjection
    {
        public bool AllowsNull { get; } = nullable || codec.ImmutableResponse is not null;

        public void Serialize(in object? value, IBufferWriter<byte> buffer)
        {
            if (value is null && !AllowsNull)
                throw Codec.Invalid("Unexpected null input item.");
            codec.Serialize(value, buffer);
        }

        public object? Deserialize(in ReadOnlySequence<byte> buffer) => codec.Deserialize(buffer);
    }

    private State? _state;

    // Keep the captured native invocation (including DTO arguments and input
    // codecs) only while both the plan and its dormant reader are live. Dropping
    // an unused stream must not accumulate invocations on a long-lived plan.
    private sealed record PendingOutput(IAsyncEnumerable<object?> Source, bool Array, bool Nullable);
    private readonly ConditionalWeakTable<OutputReader, PendingOutput> _pending = new();

    // SingleReader transfers this handle to exactly one consumer. The lease
    // follows the native reader when it supports autonomous cleanup.
    private sealed class OutputReader(SharpLinkEmitClient owner) : IAsyncEnumerable<object?>, IAsyncEnumerator<object?>
    {
        private SharpLinkEmitClient? _owner = owner;
        private IAsyncEnumerator<object?>? _active;
        private CancellationToken _token;
        private Task? _release;

        public IAsyncEnumerator<object?> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _token = cancellationToken;
            return this;
        }

        public object? Current => _active?.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_owner is not null) _active = Read();
            return _active?.MoveNextAsync() ?? default;
        }

        public ValueTask DisposeAsync()
        {
            // Publish a single exit before entering any channel code. A paused
            // Read iterator cannot be driven twice, even if disposal reenters.
            if (Volatile.Read(ref _release) is { } pending) return new(pending);
            if (Volatile.Read(ref _active) is not { } reader)
            {
                Interlocked.Exchange(ref _owner, null)?._pending.Remove(this);
                _token = default;
                // Read's finally may have cleared _active during another exit.
                return new(Volatile.Read(ref _release) ?? Task.CompletedTask);
            }

            var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _release, exit.Task, null) is { } started) return new(started);
            _ = CloseAsync(reader, exit);
            return new(exit.Task);
        }

        private async Task CloseAsync(IAsyncEnumerator<object?> reader, TaskCompletionSource exit)
        {
            ValueTask disposal;
            try { disposal = reader.DisposeAsync(); }
            catch (Exception error)
            {
                // A pending MoveNext can synchronously reject the attempt.
                // Leave the owner able to close after its read completes.
                Volatile.Write(ref _release, null);
                exit.SetException(error);
                return;
            }
            try
            {
                await disposal.ConfigureAwait(false);
                exit.SetResult();
            }
            catch (OperationCanceledException error) { exit.SetCanceled(error.CancellationToken); }
            catch (Exception error) { exit.SetException(error); }
        }

        // Keep acquisition out of the iterator state machine. After a native
        // cancellation, a suspended reader needs only Current and the failure.
        private IAsyncEnumerator<object?> Open(ref State? lease, out bool array, out bool nullable)
        {
            var client = _owner!;
            _owner = null;
            var state = client.Current;
            state.Retain();
            lease = state;
            if (!client._pending.Remove(this, out var call) ||
                !ReferenceEquals(Volatile.Read(ref client._state), state))
                throw new ObjectDisposedException(nameof(SharpLinkEmitClient));
            (array, nullable) = (call.Array, call.Nullable);
            var reader = call.Source.GetAsyncEnumerator(_token);
            _token = default;
            if (IStreamLifetime.TransferTo(reader, state)) lease = null;
            return reader;
        }

        private async IAsyncEnumerator<object?> Read()
        {
            State? lease = null;
            try
            {
                var reader = Open(ref lease, out var array, out var nullable);
                await using (reader.ConfigureAwait(false))
                    while (await reader.MoveNextAsync().ConfigureAwait(false))
                        yield return Project(array, nullable, reader.Current);
            }
            finally
            {
                _token = default;
                _active = null;
                lease?.Release();
            }
        }
    }

    /// <summary>Validates the entire immutable schema against the local Emit profile before generating any types.</summary>
    [RequiresDynamicCode("Creates collectible DTO types and compiled binary codecs using Reflection.Emit.")]
    [RequiresUnreferencedCode("The JIT codec compiler binds local generic helpers by reflection.")]
    public SharpLinkEmitClient(SharpLinkDynamicClient client) : this(client, null) { }

    /// <summary>
    /// Compiles only the named methods and their stream items, retaining the original schema indices.
    /// The complete schema is validated. Every type reachable from a selected method must be supported.
    /// </summary>
    /// <remarks>Use the original dynamic client for other methods. No invocation is retried as JSON.</remarks>
    [RequiresDynamicCode("Creates collectible DTO types and compiled binary codecs using Reflection.Emit.")]
    [RequiresUnreferencedCode("The JIT codec compiler binds local generic helpers by reflection.")]
    public static SharpLinkEmitClient ForMethods(SharpLinkDynamicClient client, params ReadOnlySpan<string> methodNames)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (methodNames.IsEmpty || methodNames.Length > client.Schema.Methods.Count)
            throw new ArgumentException("Select one or more distinct contract methods.", nameof(methodNames));
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in methodNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (!selected.Add(name))
                throw new ArgumentException("Duplicate method name.", nameof(methodNames));
        }
        return new SharpLinkEmitClient(client, selected);
    }

    [RequiresDynamicCode("Creates collectible DTO types and compiled binary codecs using Reflection.Emit.")]
    [RequiresUnreferencedCode("The JIT codec compiler binds local generic helpers by reflection.")]
    private SharpLinkEmitClient(SharpLinkDynamicClient client, HashSet<string>? methods)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!SharpLinkEmitProvider.Supported)
            throw new PlatformNotSupportedException("SharpLink Emit requires a little-endian JIT runtime.");

        var schema = client.Schema;
        SharpLinkSchemaValidator.Validate(schema);
        methods ??= schema.Methods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var included = Compiler.Reachable(client, methods);
        var context = new AssemblyLoadContext("SharpLink.Emit", isCollectible: true);
        try
        {
            // Run uses the collectible context's loader allocator. RunAndCollect would
            // introduce a second collectible allocator with a reference to this one.
            // Keep the temporary reflection context out of work scheduled by load callbacks.
            AssemblyBuilder assembly;
            using (ExecutionContext.SuppressFlow())
            using (context.EnterContextualReflection())
                assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SharpLink.LocalDtos"),
                    AssemblyBuilderAccess.Run);
            if (!assembly.IsCollectible || AssemblyLoadContext.GetLoadContext(assembly.ManifestModule.Assembly) != context)
                throw new PlatformNotSupportedException("The runtime did not place the DTO assembly in its collectible context.");
            var codecs = Compiler.Compile(assembly.DefineDynamicModule("Dtos"), schema, included);
            _state = new State(client, context, codecs, methods);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    /// <summary>
    /// Creates a DTO or argument vector from field values in schema slot order.
    /// Nested DTOs must come from this client. Arrays are borrowed for the duration of the call.
    /// </summary>
    public ITuple Create(int typeIndex, params ReadOnlySpan<object?> fields)
    {
        var codec = At(Current, typeIndex);
        if (codec.CreateRecord is null || fields.Length != codec.FieldCount)
            throw Codec.Invalid("Expected an object or argument vector with the declared number of fields.");
        return codec.CreateRecord(fields);
    }

    /// <summary>Gets the cached binary codec for a schema type. It consumes exactly one value.</summary>
    public IRpcCodec<object?> GetCodec(int typeIndex) => At(Current, typeIndex);

    /// <summary>The exact local CLR type of a selected schema node.</summary>
    public Type GetValueType(int typeIndex) => At(Current, typeIndex).ValueType;

    /// <summary>Returns a method fixed to this compiled plan.</summary>
    public DynamicMethodPlan BindMethod(string name)
    {
        var state = Current;
        _ = state.Method(name);
        return new(state.Client, state.Client.Lookup(name), this, null);
    }

    /// <inheritdoc />
    public ValueTask<object?> InvokeAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => CallAsync(methodName, arguments, null, metadata, cancellationToken);

    /// <inheritdoc />
    public ValueTask<object?> InvokeClientStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> streams, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => CallAsync(methodName, arguments, streams ?? throw new ArgumentNullException(nameof(streams)),
            metadata, cancellationToken);

    private async ValueTask<object?> CallAsync(string name, ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>>? streams, SharpLinkMetadata? metadata,
        CancellationToken token)
    {
        var state = Current;
        state.Retain();
        try
        {
            token.ThrowIfCancellationRequested();
            var request = state.Method(name);
            var (channel, method, schema) = state.Client.ResolveNative(name, streams is not null, false, token);
            ValidateRequest(request, schema, arguments);
            var inputs = streams is null ? default :
                NativeStreams<object?>.Bind(schema, streams, request.Inputs, state);
            object? value = arguments;
            if (method.Kind == RpcMethodKind.OneWay)
            {
                if (streams is null)
                    await channel.InvokeOneWayAsync(method, value, request, default(RpcNoClientStreams),
                        metadata, token).ConfigureAwait(false);
                else
                    await channel.InvokeOneWayAsync(method, value, request, inputs, metadata, token).ConfigureAwait(false);
                return null;
            }
            if (!method.HasResponsePayload)
            {
                await Send(SharpLinkDynamicClient.Acknowledgement).ConfigureAwait(false);
                return null;
            }
            var response = At(state, schema.ResponseTypeIndex);
            return Project(response.ImmutableResponse is not null, method.ResponseNullable,
                await Send(Transport(response)).ConfigureAwait(false));

            ValueTask<T> Send<T>(IRpcCodec<T> codec) => streams is null
                ? channel.InvokeUnaryAsync(method, value, request, codec, metadata, token)
                : channel.InvokeClientStreamingAsync(method, value, request, codec, inputs, metadata, token);
        }
        finally { state.Release(); }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<object?> InvokeServerStreamingAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => Output(methodName, arguments, null, metadata, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<object?> InvokeDuplexStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> streams, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
        => Output(methodName, arguments, streams ?? throw new ArgumentNullException(nameof(streams)),
            metadata, cancellationToken);

    private IAsyncEnumerable<object?> Output(string name, ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>>? streams, SharpLinkMetadata? metadata,
        CancellationToken token)
    {
        var state = Current;
        token.ThrowIfCancellationRequested();
        var request = state.Method(name);
        var (channel, method, schema) = state.Client.ResolveNative(name, streams is not null, true, token);
        ValidateRequest(request, schema, arguments);
        var response = At(state, schema.ResponseTypeIndex);
        var inputs = streams is null ? default :
            NativeStreams<object?>.Bind(schema, streams, request.Inputs, state);
        // Creating the native stream captures the same monotonic deadline as
        // generated proxies and the interpreter. It does not send a request.
        object? value = arguments;
        var codec = SchemaChannelProjection.StreamOutput(state.Client.Schema, schema.ResponseTypeIndex, Transport(response));
        var output = streams is null
            ? channel.InvokeServerStreamingAsync(method, value, request.Payload, codec, metadata, token)
            : channel.InvokeDuplexStreamingAsync(method, value, request.Payload, codec, inputs, metadata, token);
        var reader = new OutputReader(this);
        _pending.Add(reader, new(output, response.ImmutableResponse is not null, method.ResponseNullable));
        // Dispose might have cleared the table before this insertion.
        if (!ReferenceEquals(Volatile.Read(ref _state), state))
        {
            _pending.Remove(reader);
            throw new ObjectDisposedException(nameof(SharpLinkEmitClient));
        }
        return new SingleReader<object?>(reader);
    }

    private static void ValidateRequest(RequestCodec method,
        SchemaMethodDescriptor schema, ITuple? arguments)
    {
        if (schema.RequestTypeIndex < 0 ? arguments is not null : arguments?.GetType() != method.Payload.ValueType)
            throw Codec.Invalid("Expected this method's argument vector from the same Emit client.");
    }

    private static IRpcCodec<object?> Transport(Codec response)
        => response.ImmutableResponse is { } immutable ? immutable : response;

    private static object? Project(bool array, bool nullable, object? result)
    {
        if (result is null && !nullable)
            throw RpcGeneratedCodecWire.DataLoss("Unexpected null result.");
        return array ? Codec.ArrayResponse.Project(result) : result;
    }

    /// <summary>Stops new calls. The last active reader or producer releases the collectible context.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, null) is not { } state) return;
        _pending.Clear();
        state.Release();
    }

    private State Current => Volatile.Read(ref _state) ?? throw new ObjectDisposedException(nameof(SharpLinkEmitClient));

    private static Codec At(State state, int index) => (uint)index < (uint)state.Codecs.Length
        ? state.Codecs[index] ?? throw new NotSupportedException("This type is outside the selected methods.")
        : throw new ArgumentOutOfRangeException(nameof(index));
}
