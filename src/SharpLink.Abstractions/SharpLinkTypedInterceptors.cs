namespace SharpLink.Abstractions;

/// <summary>Chooses whether a generated typed interceptor method needs an ambient call snapshot.</summary>
public enum SharpLinkTypedContextMode : byte
{
    /// <summary>Preserves the ambient snapshot throughout the server pipeline and service.</summary>
    Ambient,

    /// <summary>Uses explicit call facts. Does not suppress application ExecutionContext or Activity.</summary>
    Explicit
}

/// <summary>Requests a typed interception binding for this RPC method when generating its proxy and stub.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RpcTypedInterceptionAttribute(SharpLinkTypedContextMode contextMode = SharpLinkTypedContextMode.Ambient)
    : Attribute
{
    /// <summary>Gets the context policy for the whole typed server method, including its service.</summary>
    public SharpLinkTypedContextMode ContextMode { get; } = contextMode;
}

/// <summary>Represents completion of an RPC without a response value. This is not a wire payload.</summary>
public readonly struct SharpLinkTypedNoResult;

/// <summary>A generated RPC method and its closed interception types.</summary>
public readonly struct SharpLinkTypedMethod<TRequest, TResult>
{
    /// <summary>Creates a binding for generated code. Application code uses the binding emitted for the contract.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public SharpLinkTypedMethod(RpcMethodDescriptor descriptor, SharpLinkTypedContextMode contextMode)
    {
        if (contextMode is not (SharpLinkTypedContextMode.Ambient or SharpLinkTypedContextMode.Explicit))
            throw new ArgumentOutOfRangeException(nameof(contextMode));
        Descriptor = descriptor;
        ContextMode = contextMode;
        IsInitialized = true;
    }

    /// <summary>Creates a generated binding owned by the exact CLR contract.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public SharpLinkTypedMethod(RpcMethodDescriptor descriptor, SharpLinkTypedContextMode contextMode, Type contractType)
        : this(descriptor, contextMode)
        => ContractType = contractType ?? throw new ArgumentNullException(nameof(contractType));

    internal Type? ContractType { get; }

    /// <summary>Gets the negotiated method facts.</summary>
    public RpcMethodDescriptor Descriptor { get; }

    /// <summary>Gets the declared server context policy.</summary>
    public SharpLinkTypedContextMode ContextMode { get; }

    internal bool IsInitialized { get; }
}

/// <summary>Intercepts one method without boxing its request or result.</summary>
/// <remarks>
/// Return a typed value to short-circuit, or await or directly return the result of continuing once.
/// Throw a <see cref="SharpLinkException"/> to reject a call with a structured status.
/// Handles are usable through this stage's awaits, but not after this stage has completed.
/// </remarks>
public interface ISharpLinkTypedInterceptor<TRequest, TResult>
{
    /// <summary>Executes this stage for one logical invocation.</summary>
    ValueTask<TResult> InvokeAsync(
        SharpLinkTypedInvocation<TRequest, TResult> invocation,
        SharpLinkTypedNext<TRequest, TResult> next);
}

/// <summary>Contains retainable invocation facts, not a transport session or a continuation.</summary>
/// <param name="Method">The selected generated method.</param>
/// <param name="Context">The explicit call facts. Client-side facts do not assert a server identity.</param>
/// <param name="CancellationToken">The invocation token supplied by this endpoint.</param>
public readonly record struct SharpLinkTypedCallFacts(
    RpcMethodDescriptor Method, SharpLinkCallContextValue Context, CancellationToken CancellationToken);

/// <summary>Reads the request value and facts while this interceptor stage is active.</summary>
public readonly struct SharpLinkTypedInvocation<TRequest, TResult>
{
    private readonly SharpLinkTypedInterceptorLease<TRequest, TResult>? _owner;
    private readonly long _generation;
    private readonly int _stage;

    internal SharpLinkTypedInvocation(SharpLinkTypedInterceptorLease<TRequest, TResult> owner, long generation, int stage)
        => (_owner, _generation, _stage) = (owner, generation, stage);

    /// <summary>Gets the current stage's typed request, without re-reading the transport payload.</summary>
    public TRequest Request => Owner.ReadRequest(_generation, _stage);

    /// <summary>Copies the read-only facts. This value can outlive the interceptor stage.</summary>
    public SharpLinkTypedCallFacts Facts => Owner.ReadFacts(_generation, _stage);

    /// <summary>Gets the narrowly scoped outgoing options on a Client invocation.
    /// Returns false on the Server; its incoming call facts are read-only.</summary>
    public bool TryGetClientOptions(out SharpLinkTypedClientOptions options)
    {
        var owner = Owner;
        _ = owner.ReadFacts(_generation, _stage);
        if (owner is ISharpLinkTypedClientOptionsOwner client)
        {
            options = new(client, _generation, _stage);
            return true;
        }
        options = default;
        return false;
    }

    private SharpLinkTypedInterceptorLease<TRequest, TResult> Owner
        => _owner ?? throw new InvalidOperationException("This typed invocation was not initialized.");
}

/// <summary>Continues a typed interceptor stage at most once.</summary>
/// <remarks>
/// The continuation is scoped to the stage that received it. Await or directly return the operation,
/// and consume it once. Starting the continuation does not transfer physical RPC ownership.
/// </remarks>
public readonly struct SharpLinkTypedNext<TRequest, TResult>
{
    private readonly SharpLinkTypedInterceptorLease<TRequest, TResult>? _owner;
    private readonly long _generation;
    private readonly int _stage;

    internal SharpLinkTypedNext(SharpLinkTypedInterceptorLease<TRequest, TResult> owner, long generation, int stage)
        => (_owner, _generation, _stage) = (owner, generation, stage);

    /// <summary>Continues with the current request.</summary>
    public ValueTask<TResult> InvokeAsync() => Owner.InvokeNext(_generation, _stage, false, default!);

    /// <summary>Continues with a replacement payload, without changing identity, deadline or cancellation.</summary>
    public ValueTask<TResult> InvokeAsync(TRequest replacement) => Owner.InvokeNext(_generation, _stage, true, replacement);

    private SharpLinkTypedInterceptorLease<TRequest, TResult> Owner
        => _owner ?? throw new InvalidOperationException("This typed continuation was not initialized.");
}

/// <summary>Changes outgoing metadata on a live Client interceptor stage before it starts its next stage.</summary>
public readonly struct SharpLinkTypedClientOptions
{
    private readonly ISharpLinkTypedClientOptionsOwner? _owner;
    private readonly long _generation;
    private readonly int _stage;

    internal SharpLinkTypedClientOptions(ISharpLinkTypedClientOptionsOwner owner, long generation, int stage)
        => (_owner, _generation, _stage) = (owner, generation, stage);

    /// <summary>Sets replacement outgoing metadata, or clears it when the value is null.
    /// Leaving this method unused keeps the existing metadata. This never changes a saved facts value.</summary>
    public void SetMetadata(SharpLinkMetadata? metadata)
        => (_owner ?? throw new InvalidOperationException("This typed Client options handle was not initialized."))
            .SetMetadata(_generation, _stage, metadata);
}

internal interface ISharpLinkTypedClientOptionsOwner
{
    void SetMetadata(long generation, int stage, SharpLinkMetadata? metadata);
}

internal abstract class SharpLinkTypedInterceptorLease<TRequest, TResult>
{
    internal abstract SharpLinkTypedCallFacts ReadFacts(long generation, int stage);
    internal abstract TRequest ReadRequest(long generation, int stage);
    internal abstract ValueTask<TResult> InvokeNext(long generation, int stage, bool replace, TRequest request);
}
