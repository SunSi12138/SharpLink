using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

public enum DynamicExecutionPolicy { Interpreted, EmitRequired, PreferEmit }
public enum DynamicBackend { Interpreted, Emit }
public enum DynamicValueShape { Utf8JsonOrNode, Clr }

/// <summary>Optional JIT provider. The interpreter has no dependency on the Emit assembly.</summary>
public interface IDynamicExecutionProvider
{
    /// <summary>Returns a capability failure for the prospective selection, before allocating generated code.</summary>
    string? UnsupportedReason(SharpLinkDynamicClient client, ReadOnlySpan<string> methods);
    IDynamicExecution Compile(SharpLinkDynamicClient client, ReadOnlySpan<string> methods);
}

/// <summary>Compiled execution for a fixed set of validated methods.</summary>
public interface IDynamicExecution : IDisposable
{
    ITuple Create(int typeIndex, params ReadOnlySpan<object?> fields);
    Type GetValueType(int typeIndex);
    ValueTask<object?> InvokeAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    ValueTask<object?> InvokeClientStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> streams, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    IAsyncEnumerable<object?> InvokeServerStreamingAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    IAsyncEnumerable<object?> InvokeDuplexStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> streams, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
}

public sealed partial class SharpLinkDynamicClient
{
    /// <summary>Binds an interpreted method to this immutable view.</summary>
    public DynamicMethodPlan BindMethod(string name) => new(this, Lookup(name), null, "Interpreter selected.");

    /// <summary>Fixes the execution backend before any argument construction or network dispatch.</summary>
    public DynamicExecutionPlan CreatePlan(DynamicExecutionPolicy policy = DynamicExecutionPolicy.Interpreted,
        IDynamicExecutionProvider? provider = null, params ReadOnlySpan<string> methods)
        => new(this, policy, provider, methods);
}

/// <summary>Owns the compiled subset of a single validated schema. Never retries on a different backend.</summary>
public sealed class DynamicExecutionPlan : IDisposable
{
    private readonly Dictionary<string, DynamicMethodPlan> _methods = new(StringComparer.Ordinal);
    private readonly IDynamicExecution? _compiled;
    private int _disposed;

    internal DynamicExecutionPlan(SharpLinkDynamicClient client, DynamicExecutionPolicy policy,
        IDynamicExecutionProvider? provider, ReadOnlySpan<string> methods)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        var selected = methods.IsEmpty ? client.Schema.Methods.Select(m => m.Name).ToArray() : methods.ToArray();
        var choices = new Dictionary<string, string?>(StringComparer.Ordinal);
        var compile = new List<string>();
        foreach (var name in selected)
        {
            _ = client.Lookup(name);
            if (choices.ContainsKey(name)) throw new ArgumentException("Duplicate method.", nameof(methods));
            string? reason = policy == DynamicExecutionPolicy.Interpreted ? "Interpreter selected." :
                provider is null ? "No Emit provider installed." :
                provider.UnsupportedReason(client, [.. compile, name]);
            if (reason is null) compile.Add(name);
            else if (policy == DynamicExecutionPolicy.EmitRequired)
                throw new NotSupportedException($"{name}: {reason}");
            choices.Add(name, reason);
        }
        if (compile.Count > 0) _compiled = provider!.Compile(client, compile.ToArray());
        foreach (var (name, reason) in choices)
            _methods.Add(name, new(client, client.Lookup(name), reason is null ? _compiled : null, reason, this));
    }

    public DynamicMethodPlan BindMethod(string name)
    {
        Check();
        return _methods.TryGetValue(name, out var method) ? method :
            throw new NotSupportedException($"Method '{name}' was not selected.");
    }

    internal void Check() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _compiled?.Dispose();
    }
}

/// <summary>A method's backend, wire indices and execution entry points, fixed at binding time.</summary>
public sealed class DynamicMethodPlan
{
    private readonly SharpLinkDynamicClient _client;
    private readonly IDynamicExecution? _compiled;
    private readonly DynamicExecutionPlan? _owner;

    internal DynamicMethodPlan(SharpLinkDynamicClient client, SchemaMethodDescriptor method,
        IDynamicExecution? compiled, string? reason, DynamicExecutionPlan? owner = null)
        => (_client, Schema, _compiled, Reason, _owner) = (client, method, compiled, reason, owner);

    public SchemaMethodDescriptor Schema { get; }
    public DynamicBackend Backend => _compiled is null ? DynamicBackend.Interpreted : DynamicBackend.Emit;
    public DynamicValueShape ValueShape => _compiled is null ? DynamicValueShape.Utf8JsonOrNode : DynamicValueShape.Clr;
    public string? Reason { get; }

    private IDynamicExecution Emitted()
    {
        _owner?.Check();
        return _compiled ?? throw new InvalidOperationException("Use the UTF-8 JSON or JsonNode entry point.");
    }

    private SharpLinkDynamicClient Interpreted()
    {
        _owner?.Check();
        return _compiled is null ? _client : throw new InvalidOperationException("Use this plan's CLR values.");
    }

    public Type GetValueType(int typeIndex) => Emitted().GetValueType(typeIndex);

    public ITuple Create(int typeIndex, params ReadOnlySpan<object?> fields) => Emitted().Create(typeIndex, fields);

    public ITuple CreateArguments(params ReadOnlySpan<object?> fields) => Create(Schema.RequestTypeIndex, fields);

    public ValueTask<object?> InvokeAsync(ITuple? arguments = null, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Emitted().InvokeAsync(Schema.Name, arguments, metadata, cancellationToken);

    public ValueTask<object?> InvokeClientStreamingAsync(ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> inputs, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Emitted().InvokeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<object?> InvokeServerStreamingAsync(ITuple? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Emitted().InvokeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<object?> InvokeDuplexAsync(ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> inputs, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Emitted().InvokeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    public ValueTask<byte[]> InvokeUtf8Async(ReadOnlyMemory<byte> arguments = default,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeAsync(Schema.Name, arguments, metadata, cancellationToken);

    public ValueTask<JsonNode?> InvokeNodeAsync(JsonNode? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeAsync(Schema.Name, arguments, metadata, cancellationToken);

    public ValueTask<byte[]> InvokeUtf8ClientStreamingAsync(ReadOnlyMemory<byte> arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<byte[]> InvokeUtf8ServerStreamingAsync(ReadOnlyMemory<byte> arguments = default,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<byte[]> InvokeUtf8DuplexAsync(ReadOnlyMemory<byte> arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    public ValueTask<JsonNode?> InvokeNodeClientStreamingAsync(JsonNode? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<JsonNode?> InvokeNodeServerStreamingAsync(JsonNode? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken);

    public IAsyncEnumerable<JsonNode?> InvokeNodeDuplexAsync(JsonNode? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);
}
