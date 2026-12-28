namespace SharpLink.Client;

/// <summary>Identifies the endpoint-selection policy currently published by a multi-endpoint Client.</summary>
public enum SharpLinkEndpointSelectionPolicyKind
{
    /// <summary>One of SharpLink's built-in load-balancing strategies.</summary>
    BuiltIn,

    /// <summary>An application-owned <see cref="ISharpLinkEndpointSelector"/>.</summary>
    Custom
}

/// <summary>Describes one immutable endpoint-selection policy generation.</summary>
/// <param name="Generation">The monotonically increasing publication generation.</param>
/// <param name="Kind">Whether the generation uses a built-in or custom selector.</param>
/// <param name="BuiltInStrategy">The built-in strategy, or null for a custom selector.</param>
public readonly record struct SharpLinkEndpointSelectionPolicySnapshot(
    ulong Generation,
    SharpLinkEndpointSelectionPolicyKind Kind,
    SharpLinkLoadBalancingStrategy? BuiltInStrategy);

/// <summary>Optional runtime endpoint-selection control for a Client that owns an endpoint cluster.</summary>
public interface ISharpLinkClientEndpointSelectionControl
{
    /// <summary>Gets one complete policy snapshot when the active topology has an endpoint selector.</summary>
    bool TryGetEndpointSelectionPolicySnapshot(out SharpLinkEndpointSelectionPolicySnapshot snapshot);

    /// <summary>Attempts to publish a built-in strategy for future physical attempts.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateLoadBalancing(SharpLinkLoadBalancingStrategy strategy);

    /// <summary>Attempts to publish an application-owned selector for future physical attempts.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateEndpointSelector(ISharpLinkEndpointSelector selector);
}

/// <summary>Runtime endpoint-selection configuration for multi-endpoint SharpLink clients.</summary>
/// <remarks>
/// Publication changes only how a future physical attempt selects from its captured Ready endpoint
/// snapshot. Healthy sessions and resolver topology are not rebuilt. One physical attempt captures
/// one complete policy generation; a later retry attempt may observe a newer generation.
/// </remarks>
public static class SharpLinkEndpointSelectionRuntimeExtensions
{
    /// <summary>Gets the currently published endpoint-selection policy generation.</summary>
    public static SharpLinkEndpointSelectionPolicySnapshot GetEndpointSelectionPolicySnapshot(
        this ISharpLinkClient client)
        => client.TryGetEndpointSelectionPolicySnapshot(out var snapshot)
            ? snapshot
            : throw new NotSupportedException("This Client does not expose a runtime endpoint-selection policy.");

    /// <summary>Gets a policy snapshot without requiring the implementation or active topology to own a selector.</summary>
    public static bool TryGetEndpointSelectionPolicySnapshot(
        this ISharpLinkClient client,
        out SharpLinkEndpointSelectionPolicySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkClientEndpointSelectionControl runtime &&
            runtime.TryGetEndpointSelectionPolicySnapshot(out snapshot))
        {
            return true;
        }

        snapshot = default;
        return false;
    }
}
