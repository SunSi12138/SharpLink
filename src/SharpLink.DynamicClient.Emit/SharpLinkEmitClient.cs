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
/// Compiles a single discovered contract for repeated unary and one-way calls on a JIT runtime.
/// The caller retains ownership of the underlying native client.
/// </summary>
public sealed class SharpLinkEmitClient : IDisposable
{
    private sealed record State(SharpLinkDynamicClient Client, AssemblyLoadContext Context, Codec?[] Codecs,
        HashSet<string>? Methods);
    private State? _state;

    /// <summary>Validates the entire immutable schema against the local Emit profile before generating any types.</summary>
    [RequiresDynamicCode("Creates collectible DTO types and compiled binary codecs using Reflection.Emit.")]
    [RequiresUnreferencedCode("The JIT codec compiler binds local generic helpers by reflection.")]
    public SharpLinkEmitClient(SharpLinkDynamicClient client) : this(client, null) { }

    /// <summary>
    /// Compiles only the named unary and one-way methods, retaining the original schema indices.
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
        if (!RuntimeFeature.IsDynamicCodeSupported || !RuntimeFeature.IsDynamicCodeCompiled || !BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("SharpLink Emit requires a little-endian JIT runtime.");

        var schema = client.Schema;
        SharpLinkSchemaValidator.Validate(schema);
        var included = methods is null ? null : Compiler.Reachable(client, methods);
        Compiler.CheckProfile(schema.Types, included);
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
            var codecs = Compiler.Compile(assembly.DefineDynamicModule("Dtos"), schema.Types, included);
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

    /// <summary>
    /// Invokes a unary or one-way method with its emitted argument vector, or null for an empty request.
    /// Composite results implement <see cref="ITuple"/>. Acknowledgements and one-way calls return null.
    /// </summary>
    public async ValueTask<object?> InvokeAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        var state = Current;
        var (channel, method, schema) = state.Client.ResolveUnary(methodName, cancellationToken);
        if (state.Methods is not null && !state.Methods.Contains(methodName))
            throw new NotSupportedException("The method was not selected for this Emit client.");
        var request = schema.RequestTypeIndex < 0 ? Codec.Empty : At(state, schema.RequestTypeIndex);
        if (schema.RequestTypeIndex < 0 ? arguments is not null : arguments?.GetType() != request.ValueType)
            throw Codec.Invalid("Expected this method's argument vector from the same Emit client.");
        object? value = arguments;
        if (method.Kind == RpcMethodKind.OneWay)
        {
            await channel.InvokeOneWayAsync<object?, RpcNoClientStreams>(method, value, request, default(RpcNoClientStreams),
                metadata, cancellationToken).ConfigureAwait(false);
            return null;
        }
        if (!method.HasResponsePayload)
        {
            await channel.InvokeUnaryAsync<object?, SharpLinkNoResponse>(method, value, request,
                SharpLinkDynamicClient.Acknowledgement,
                metadata, cancellationToken).ConfigureAwait(false);
            return null;
        }
        var response = At(state, schema.ResponseTypeIndex);
        IRpcCodec<object?> transport = response.ImmutableResponse is { } immutable ? immutable : response;
        var result = await channel.InvokeUnaryAsync<object?, object?>(method, value, request,
            transport, metadata, cancellationToken).ConfigureAwait(false);
        if (result is null && !method.ResponseNullable)
            throw RpcGeneratedCodecWire.DataLoss("Unexpected null result.");
        return response.ImmutableResponse is null ? result : Codec.ArrayResponse.Project(result);
    }

    /// <summary>
    /// Releases the per-contract cache and requests unload. Drop all borrowed codecs and generated objects
    /// and allow in-flight calls to complete before expecting the assembly to be collected.
    /// </summary>
    public void Dispose() => Interlocked.Exchange(ref _state, null)?.Context.Unload();

    private State Current => Volatile.Read(ref _state) ?? throw new ObjectDisposedException(nameof(SharpLinkEmitClient));

    private static Codec At(State state, int index) => (uint)index < (uint)state.Codecs.Length
        ? state.Codecs[index] ?? throw new NotSupportedException("This type is outside the selected methods.")
        : throw new ArgumentOutOfRangeException(nameof(index));
}
