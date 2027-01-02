using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

/// <summary>Controls the backend selection made when creating an execution plan.</summary>
public enum DynamicExecutionPolicy
{
    /// <summary>Use the schema interpreter for every method.</summary>
    Interpreted,
    /// <summary>Fail planning if any selected method cannot be compiled.</summary>
    EmitRequired,
    /// <summary>Compile supported methods and interpret the rest.</summary>
    PreferEmit
}

/// <summary>The fixed execution backend of a bound method.</summary>
public enum DynamicBackend
{
    /// <summary>Schema-driven binary transcoding.</summary>
    Interpreted,
    /// <summary>Compiled binary codecs.</summary>
    Emit
}

/// <summary>The caller-visible value representation of a bound method.</summary>
public enum DynamicValueShape
{
    /// <summary>UTF-8 JSON or JsonNode.</summary>
    Utf8JsonOrNode,
    /// <summary>Exact CLR values and plan-local DTOs.</summary>
    Clr
}

/// <summary>Optional JIT provider. The interpreter has no dependency on the Emit assembly.</summary>
public interface IDynamicExecutionProvider
{
    /// <summary>Returns a capability failure for the prospective selection, before allocating generated code.</summary>
    string? UnsupportedReason(SharpLinkDynamicClient client, ReadOnlySpan<string> methods);
    /// <summary>Compiles all accepted methods together so they share one type table.</summary>
    IDynamicExecution Compile(SharpLinkDynamicClient client, ReadOnlySpan<string> methods);
}

/// <summary>Compiled execution for a fixed set of validated methods.</summary>
public interface IDynamicExecution : IDisposable
{
    /// <summary>Constructs a record using declared field slot order.</summary>
    ITuple Create(int typeIndex, params ReadOnlySpan<object?> fields);
    /// <summary>Gets the exact CLR projection of a selected schema type.</summary>
    Type GetValueType(int typeIndex);
    /// <summary>Calls a unary method or sends a notification.</summary>
    ValueTask<object?> InvokeAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    /// <summary>Uploads named streams and awaits a result or local notification completion.</summary>
    ValueTask<object?> InvokeClientStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> streams, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    /// <summary>Reads one server stream using compiled item codecs.</summary>
    IAsyncEnumerable<object?> InvokeServerStreamingAsync(string methodName, ITuple? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default);
    /// <summary>Exchanges named inputs and a single output stream concurrently.</summary>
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

    /// <summary>Returns the preselected plan for an exact method name.</summary>
    public DynamicMethodPlan BindMethod(string name)
    {
        Check();
        return _methods.TryGetValue(name, out var method) ? method :
            throw new NotSupportedException($"Method '{name}' was not selected.");
    }

    internal void Check() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>Rejects new calls and streams awaiting their first read. Active readers can finish.</summary>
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

    /// <summary>Gets the validated method metadata and type indices.</summary>
    public SchemaMethodDescriptor Schema { get; }
    /// <summary>Gets the backend selected before the first call.</summary>
    public DynamicBackend Backend => _compiled is null ? DynamicBackend.Interpreted : DynamicBackend.Emit;
    /// <summary>Gets the representation expected by this method.</summary>
    public DynamicValueShape ValueShape => _compiled is null ? DynamicValueShape.Utf8JsonOrNode : DynamicValueShape.Clr;
    /// <summary>Explains interpreter selection, or returns null for emitted methods.</summary>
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

    private IAsyncEnumerable<T> Output<T>(IAsyncEnumerable<T> source)
        => _owner is null ? source : new SingleReader<T>(source, _owner);

    /// <summary>Gets the exact CLR type required by an emitted slot.</summary>
    public Type GetValueType(int typeIndex) => Emitted().GetValueType(typeIndex);

    /// <summary>Builds a record from fields in schema slot order.</summary>
    public ITuple Create(int typeIndex, params ReadOnlySpan<object?> fields) => Emitted().Create(typeIndex, fields);

    /// <summary>Builds the ordinary argument vector, excluding all stream parameters.</summary>
    public ITuple CreateArguments(params ReadOnlySpan<object?> fields) => Create(Schema.RequestTypeIndex, fields);

    /// <summary>Invokes a compiled unary or one-way operation.</summary>
    public ValueTask<object?> InvokeAsync(ITuple? arguments = null, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Emitted().InvokeAsync(Schema.Name, arguments, metadata, cancellationToken);

    /// <summary>Uploads named CLR streams and returns the compiled result.</summary>
    public ValueTask<object?> InvokeClientStreamingAsync(ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> inputs, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Emitted().InvokeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    /// <summary>Reads the single-use output of a compiled server stream.</summary>
    public IAsyncEnumerable<object?> InvokeServerStreamingAsync(ITuple? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Output(Emitted().InvokeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken));

    /// <summary>Exchanges named CLR inputs and a single-use compiled output.</summary>
    public IAsyncEnumerable<object?> InvokeDuplexAsync(ITuple? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<object?>> inputs, CancellationToken cancellationToken = default,
        SharpLinkMetadata? metadata = null)
        => Output(Emitted().InvokeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken));

    /// <summary>Invokes an interpreted unary or one-way operation using UTF-8 JSON.</summary>
    public ValueTask<byte[]> InvokeUtf8Async(ReadOnlyMemory<byte> arguments = default,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeAsync(Schema.Name, arguments, metadata, cancellationToken);

    /// <summary>Invokes an interpreted unary or one-way operation using JSON nodes.</summary>
    public ValueTask<JsonNode?> InvokeNodeAsync(JsonNode? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeAsync(Schema.Name, arguments, metadata, cancellationToken);

    /// <summary>Uploads named UTF-8 JSON streams and returns the interpreted result.</summary>
    public ValueTask<byte[]> InvokeUtf8ClientStreamingAsync(ReadOnlyMemory<byte> arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    /// <summary>Reads one interpreted stream as UTF-8 JSON buffers.</summary>
    public IAsyncEnumerable<byte[]> InvokeUtf8ServerStreamingAsync(ReadOnlyMemory<byte> arguments = default,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Output(Interpreted().InvokeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken));

    /// <summary>Exchanges named UTF-8 JSON streams with the service.</summary>
    public IAsyncEnumerable<byte[]> InvokeUtf8DuplexAsync(ReadOnlyMemory<byte> arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Output(Interpreted().InvokeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken));

    /// <summary>Uploads named JSON node streams and returns the interpreted result.</summary>
    public ValueTask<JsonNode?> InvokeNodeClientStreamingAsync(JsonNode? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Interpreted().InvokeNodeClientStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken);

    /// <summary>Reads one interpreted server stream as JSON nodes.</summary>
    public IAsyncEnumerable<JsonNode?> InvokeNodeServerStreamingAsync(JsonNode? arguments = null,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Output(Interpreted().InvokeNodeServerStreamingAsync(Schema.Name, arguments, metadata, cancellationToken));

    /// <summary>Exchanges named JSON node streams with the service.</summary>
    public IAsyncEnumerable<JsonNode?> InvokeNodeDuplexAsync(JsonNode? arguments,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> inputs,
        CancellationToken cancellationToken = default, SharpLinkMetadata? metadata = null)
        => Output(Interpreted().InvokeNodeDuplexStreamingAsync(Schema.Name, inputs, arguments, metadata, cancellationToken));
}
