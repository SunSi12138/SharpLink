using System.Linq;

namespace SharpLink.Runtime;

public sealed partial class SharpLinkRuntimeContext
{
    // Reservations cover preparation through final cleanup. Publications cover the
    // shorter interval during which this generation belongs in the codec catalog.
    // A service can still be disposing after another endpoint has removed its routes.
    private sealed class SharedManifest(RpcGeneratedManifestRegistration registration)
    {
        internal readonly RpcGeneratedManifestRegistration Registration = registration;
        internal int Reservations = 1;
        internal int Publications;
    }

    internal RpcGeneratedManifestRegistration PrepareEndpointManifest(ISharpLinkGeneratedAssemblyManifest manifest)
    {
        if (_sharing is not { } owner)
            return PrepareGeneratedManifest(manifest);

        var assembly = manifest.OwnerAssembly;
        while (true)
        {
            SharedManifest? existing;
            lock (_registrationGate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (owner.Dynamic.TryGetValue(assembly, out existing))
                    checked { existing.Reservations++; }
            }
            if (existing is not null)
            {
                try
                {
                    if (manifest.RpcAssemblyHash != existing.Registration.Manifest.RpcAssemblyHash)
                        throw new InvalidOperationException("The same assembly produced inconsistent manifest identities.");
                    return existing.Registration;
                }
                catch
                {
                    AbandonEndpointManifest(existing.Registration);
                    throw;
                }
            }

            // Never run adapter constructors or disposal callbacks under the registry lock.
            var prepared = PrepareGeneratedManifest(manifest);
            var reserved = false;
            try
            {
                lock (_registrationGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    if (owner.Dynamic.TryAdd(assembly, new SharedManifest(prepared)))
                    {
                        reserved = true;
                        return prepared;
                    }
                }
            }
            finally
            {
                if (!reserved)
                    prepared.Dispose();
            }
        }
    }

    internal bool TryPublishEndpointCodecs(
        IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> candidate,
        RpcGeneratedManifestRegistration? pending = null,
        RpcGeneratedManifestRegistration? retiring = null)
    {
        if (_sharing is not { } owner)
            return TryPublishGeneratedCodecs(candidate, pending);

        // Endpoint candidates reflect only that endpoint's own replacements. A sibling
        // may have committed since preparation, so merge the exact assembly delta into
        // the current context snapshot and re-check the revision after validation.
        var registration = pending ?? retiring ?? throw new ArgumentNullException(nameof(retiring));
        SharedManifest entry;
        long revision;
        RpcGeneratedManifestRegistration[] active;
        IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> current;
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            entry = owner.Dynamic[registration.OwnerAssembly];
            if (!ReferenceEquals(entry.Registration, registration))
                throw new InvalidOperationException("The assembly generation is no longer reserved.");
            if (retiring is not null && entry.Publications == 0)
                throw new InvalidOperationException("The assembly generation is no longer published.");
            // Another endpoint already owns this immutable generation. Only the
            // first publication and last withdrawal change the provider snapshot.
            if (pending is not null && entry.Publications > 0 ||
                retiring is not null && entry.Publications > 1)
            {
                entry.Publications += pending is not null ? 1 : -1;
                _publicationRevision++;
                return true;
            }
            revision = _publicationRevision;
            active = [.. _manifestRegistrations];
            current = CreateGeneratedCodecSnapshot();
        }

        var next = new Dictionary<Type, RpcGeneratedCodecRegistration>(current);
        if (pending is not null)
        {
            foreach (var (type, codec) in pending.Codecs)
            {
                if (!next.TryAdd(type, codec) && !HasSameGeneratedCodecIdentity(next[type].Factory, codec.Factory))
                    throw new InvalidOperationException($"Shared Codec conflict for '{type.FullName}'.");
            }
            ValidateReferencedCodecDependencies([pending], next);
        }
        else
        {
            active = active.Where(item => !ReferenceEquals(item, retiring)).ToArray();
            foreach (var type in registration.Codecs.Keys)
            {
                if (!next.TryGetValue(type, out var selected) || !ReferenceEquals(selected.Owner, retiring))
                    continue;
                next.Remove(type);
                foreach (var other in active)
                {
                    if (!other.Codecs.TryGetValue(type, out var replacement))
                        continue;
                    next.Add(type, replacement);
                    break;
                }
            }
        }
        ValidateReferencedCodecDependencies(active, next);

        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (revision != _publicationRevision)
                return false;
            registration.ThrowIfPublicationRetired();
            if (pending is not null)
            {
                AdoptGeneratedManifest(pending);
                entry.Publications++;
            }
            else if (--entry.Publications == 0)
            {
                DetachManifestLocked(registration);
            }
            ((RpcCodecProvider)Codecs).PublishGeneratedRegistrations(next);
            _publicationRevision++;
            return true;
        }
    }

    internal void AbandonEndpointManifest(RpcGeneratedManifestRegistration? registration)
    {
        if (registration is null)
            return;
        if (_sharing is null)
            registration.Dispose();
        else
            ReleaseEndpointManifest(registration);
    }

    internal void ReleaseEndpointManifest(RpcGeneratedManifestRegistration registration)
    {
        if (_sharing is { } owner)
        {
            lock (_registrationGate)
            {
                // Final owner disposal assumes all remaining registrations under this gate.
                if (_disposed != 0)
                    return;
                var entry = owner.Dynamic[registration.OwnerAssembly];
                if (--entry.Reservations != 0)
                    return;
                owner.Dynamic.Remove(registration.OwnerAssembly);
            }
        }
        ReleaseGeneratedManifest(registration);
    }
}
