namespace SharpLink;

/// <summary>Node endpoints backed by local ring buffers and anonymous pipe offers.</summary>
public static class NodeIpcExtensions
{
    /// <summary>Registers a same-user shared-memory listener with a snapshot of the ring limits.</summary>
    public static SharpLinkNodeBuilder ListenSharedMemory(this SharpLinkNodeBuilder builder, string name,
        string address, SharedMemoryTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var snapshot = options?.CloneValidated();
        return builder.Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(
            new SharedMemoryServerTransportListener(address, snapshot)));
    }

    /// <summary>Registers a dialer that opens an independent shared-memory mapping for each session.</summary>
    public static SharpLinkNodeBuilder DialSharedMemory(this SharpLinkNodeBuilder builder, string name,
        string address, SharedMemoryTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var snapshot = options?.CloneValidated();
        return builder.Dial(name, () => new SharedMemoryClientTransportFactory(address, snapshot));
    }

    /// <summary>Registers a bounded offer queue. Obtain handles after starting the node.</summary>
    public static SharpLinkNodeBuilder ListenAnonymousPipe(this SharpLinkNodeBuilder builder, string name,
        int pendingOffers = 64)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pendingOffers);
        return builder.Listen(name, _ => ValueTask.FromResult<IServerTransportListener>(
            new AnonymousPipeServerTransportListener(pendingOffers)));
    }

    /// <summary>Registers a single inherited handle pair in a child process.</summary>
    public static SharpLinkNodeBuilder DialAnonymousPipe(this SharpLinkNodeBuilder builder, string name,
        string inHandle, string outHandle)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(inHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(outHandle);
        return builder.Dial(name, () => new AnonymousPipeClientTransportFactory(inHandle, outHandle));
    }

    /// <summary>Consumes a same-process offer when the node starts. Keep the offer alive until then.</summary>
    public static SharpLinkNodeBuilder DialAnonymousPipe(this SharpLinkNodeBuilder builder, string name, AnonymousPipeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Dial(name, offer.CreateLocalClientTransportFactory);
    }
}

public sealed partial class SharpLinkNode
{
    /// <summary>Allocates a one-shot pipe offer. Call CompleteHandleTransfer after a child inherits both handles.</summary>
    public ValueTask<AnonymousPipeOffer> AllocateAnonymousPipeAsync(string endpoint,
        CancellationToken cancellationToken = default)
    {
        IAnonymousPipeAllocator allocator;
        lock (_gate)
        {
            if (_state != NodeState.Running) throw new InvalidOperationException("The node is not running.");
            if (!_listeners.TryGetValue(endpoint, out var listener) || listener is not IAnonymousPipeAllocator pipes)
                throw new ArgumentException("Unknown anonymous pipe listener.", nameof(endpoint));
            allocator = pipes;
        }
        return allocator.AllocateAsync(cancellationToken);
    }
}
