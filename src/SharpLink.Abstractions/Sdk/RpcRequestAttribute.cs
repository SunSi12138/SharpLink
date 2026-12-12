namespace SharpLink.Sdk;

/// <summary>Chooses a shared typed interception request for a multi-parameter Unary RPC.</summary>
/// <remarks>The request type does not change the RPC signature, codec or wire format.</remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class RpcRequestAttribute(Type requestType) : Attribute
{
    /// <summary>The public readonly struct projected from the business parameters.</summary>
    public Type RequestType { get; } = requestType;
}
