using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;

namespace SharpLink.DynamicClient.Emit;

/// <summary>Explicitly enables the collectible JIT backend for dynamic execution plans.</summary>
public sealed class SharpLinkEmitProvider : IDynamicExecutionProvider
{
    private delegate IDynamicExecution Factory(SharpLinkDynamicClient client, ReadOnlySpan<string> methods);
    private readonly Factory _compile;
    private readonly Func<SharpLinkDynamicClient, IEnumerable<string>, bool[]> _validate;

    /// <summary>Creates an opt-in JIT provider for dynamic execution plans.</summary>
    [RequiresDynamicCode("Enables the collectible CLR code generator.")]
    [RequiresUnreferencedCode("The JIT provider reflects over its local helpers.")]
    public SharpLinkEmitProvider()
    {
        _validate = Compiler.Reachable;
        _compile = static (client, methods) => SharpLinkEmitClient.ForMethods(client, methods);
    }

    internal static bool Supported => RuntimeFeature.IsDynamicCodeSupported &&
        RuntimeFeature.IsDynamicCodeCompiled && BitConverter.IsLittleEndian;

    /// <inheritdoc />
    public string? UnsupportedReason(SharpLinkDynamicClient client, ReadOnlySpan<string> methods)
    {
        if (!Supported) return "SharpLink Emit requires a little-endian JIT runtime.";
        try
        {
            _validate(client, methods.ToArray());
            return null;
        }
        catch (NotSupportedException error) { return error.Message; }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
        {
            return error.Message;
        }
    }

    /// <inheritdoc />
    public IDynamicExecution Compile(SharpLinkDynamicClient client, ReadOnlySpan<string> methods)
        => _compile(client, methods);
}
