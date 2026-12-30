using System.Linq;

namespace SharpLink.Abstractions;

/// <summary>A single registration in the current ordered typed interceptor configuration.</summary>
public readonly record struct SharpLinkInterceptorEntry(Guid Id, SharpLinkInterceptorRegistration Registration, bool Enabled);

// The built-in runtime serializes all edits with its own shutdown and fault transitions.
// Only registry code may supply the action. User sequences must already be materialized.
internal interface IInterceptorRegistryOwner
{
    SharpLinkRuntimeConfigurationUpdateResult TryPublishInterceptorEdit(Action publish);
}

/// <summary>Publishes whole immutable configurations for subsequent calls.</summary>
/// <remarks>
/// Reads remain available after shutdown. A write to a registry whose owner no longer
/// accepts configuration throws <see cref="InvalidOperationException"/>.
/// </remarks>
public sealed class SharpLinkInterceptorRegistry
{
    private readonly Lock? _standaloneGate;
    private readonly WeakReference<IInterceptorRegistryOwner>? _owner;
    private readonly bool _detachedResults;
    private Generation _current;

    internal SharpLinkInterceptorRegistry(UnaryInterceptorStage[] initial, bool detachedResults = false,
        IInterceptorRegistryOwner? owner = null)
    {
        if (owner is null)
            _standaloneGate = new Lock();
        else
            _owner = new(owner);
        _detachedResults = detachedResults;
        var entries = initial.Select(static stage => new SharpLinkInterceptorEntry(Guid.NewGuid(),
            SharpLinkInterceptorRegistration.FromStage(stage), true)).ToArray();
        _current = new Generation(Array.AsReadOnly(entries), MakeChain(entries, previous: null));
    }

    internal RpcGeneratedUnaryInterceptors? Capture() => Volatile.Read(ref _current).Chain;

    /// <summary>Gets the current immutable order, including disabled registrations.</summary>
    public IReadOnlyList<SharpLinkInterceptorEntry> GetSnapshot() => Volatile.Read(ref _current).Entries;

    /// <summary>Appends an independently addressable entry, even when the definition is already registered.</summary>
    public Guid Add(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var entry = new SharpLinkInterceptorEntry(Guid.NewGuid(), registration, true);
        Edit(() => Publish([.. _current.Entries, entry]));
        return entry.Id;
    }

    /// <summary>Removes the entry when it exists.</summary>
    public bool Remove(Guid id)
    {
        return EditEntry(() =>
        {
            var entries = _current.Entries.ToList();
            var index = entries.FindIndex(entry => entry.Id == id);
            if (index < 0)
                return false;
            entries.RemoveAt(index);
            Publish(entries.ToArray());
            return true;
        });
    }

    /// <summary>Enables or disables the entry without changing its position.</summary>
    public bool SetEnabled(Guid id, bool enabled)
    {
        return EditEntry(() =>
        {
            var entries = _current.Entries.ToArray();
            var index = Array.FindIndex(entries, entry => entry.Id == id);
            if (index < 0)
                return false;
            if (entries[index].Enabled != enabled)
            {
                entries[index] = entries[index] with { Enabled = enabled };
                Publish(entries);
            }
            return true;
        });
    }

    /// <summary>Moves the entry to a zero-based position in the whole order, including disabled registrations.</summary>
    public bool Move(Guid id, int index)
    {
        return EditEntry(() =>
        {
            var entries = _current.Entries.ToList();
            var previous = entries.FindIndex(entry => entry.Id == id);
            if (previous < 0)
                return false;
            if ((uint)index >= (uint)entries.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            if (previous != index)
            {
                var entry = entries[previous];
                entries.RemoveAt(previous);
                entries.Insert(index, entry);
                Publish(entries.ToArray());
            }
            return true;
        });
    }

    /// <summary>Replaces one entry without changing its ID, position, or enabled state.</summary>
    public bool Replace(Guid id, SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return EditEntry(() =>
        {
            var entries = _current.Entries.ToArray();
            var index = Array.FindIndex(entries, entry => entry.Id == id);
            if (index < 0)
                return false;
            entries[index] = entries[index] with { Registration = registration };
            Publish(entries);
            return true;
        });
    }

    /// <summary>Replaces the complete typed chain in the supplied order, with new registration IDs.</summary>
    public void Replace(IEnumerable<SharpLinkInterceptorRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        // Enumeration can call user code; do it before acquiring the configuration gate.
        var entries = registrations.Select(static registration => new SharpLinkInterceptorEntry(Guid.NewGuid(),
            registration ?? throw new ArgumentException("A registration cannot be null.", nameof(registrations)), true)).ToArray();
        Edit(() => Publish(entries));
    }

    /// <summary>Removes all typed interceptors from subsequent calls.</summary>
    public void Clear() => Edit(() => Publish([]));

    internal SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptors(IEnumerable<ISharpLinkInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);
        var entries = interceptors.Select(static interceptor => new SharpLinkInterceptorEntry(Guid.NewGuid(),
            SharpLinkInterceptorRegistration.Around(interceptor ??
                throw new ArgumentException("An interceptor cannot be null.", nameof(interceptors))), true)).ToArray();
        return TryEdit(() => Publish(entries));
    }

    private bool EditEntry(Func<bool> edit)
    {
        var found = false;
        Edit(() => found = edit());
        return found;
    }

    private void Edit(Action edit)
    {
        var result = TryEdit(edit);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message);
    }

    private SharpLinkRuntimeConfigurationUpdateResult TryEdit(Action edit)
    {
        // A retained registry must not keep a stopped runtime or its connection graph alive.
        if (_owner is not null)
            return _owner.TryGetTarget(out var owner)
                ? owner.TryPublishInterceptorEdit(edit)
                : SharpLinkRuntimeConfigurationUpdateResult.Failure(
                    SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
                    "The interceptor registry owner is no longer available.");

        lock (_standaloneGate!)
            edit();
        return SharpLinkRuntimeConfigurationUpdateResult.Success();
    }

    private void Publish(SharpLinkInterceptorEntry[] entries)
    {
        var chain = MakeChain(entries, _current.Chain);
        Volatile.Write(ref _current, new Generation(Array.AsReadOnly(entries), chain));
    }

    private RpcGeneratedUnaryInterceptors? MakeChain(SharpLinkInterceptorEntry[] entries, RpcGeneratedUnaryInterceptors? previous)
    {
        var stages = entries.Where(static entry => entry.Enabled).Select(static entry => entry.Registration.Stage).ToArray();
        return stages.Length == 0 ? null : new RpcGeneratedUnaryInterceptors(stages, _detachedResults, previous)
        {
            ObservesTransportResponses = _detachedResults
        };
    }

    private sealed record Generation(IReadOnlyList<SharpLinkInterceptorEntry> Entries, RpcGeneratedUnaryInterceptors? Chain);
}
