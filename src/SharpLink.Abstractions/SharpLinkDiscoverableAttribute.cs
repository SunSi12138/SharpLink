namespace SharpLink.Abstractions;

/// <summary>
/// Opts a contract interface into compile-time pure-data schema generation for runtime
/// introspection without ever transmitting executable assemblies (RFC-003 Part B).
/// </summary>
[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class SharpLinkDiscoverableAttribute : Attribute
{
    /// <summary>Gets or sets an optional logical version label exposed in the pure-data schema.</summary>
    public string? Version { get; init; }
}
