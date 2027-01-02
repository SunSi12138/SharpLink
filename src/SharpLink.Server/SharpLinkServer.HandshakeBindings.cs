namespace SharpLink.Server;

internal sealed partial class ServiceRegistration
{
    // Populated once under the registry gate on first handshake use. A normal
    // Bind without a method list still needs the registered fingerprint.
    private Dictionary<long, SharpLinkGeneratedMethodDescriptor>? _methodSignatures;

    internal bool IsHandshakeCompatible(ReadOnlySpan<HandshakeMethod> methods, bool sameFingerprint)
    {
        if (methods.IsEmpty)
            return sameFingerprint;
        var signatures = _methodSignatures ??= _contractDescriptor.Methods.ToDictionary(static method => method.MethodId);
        foreach (var method in methods)
        {
            if (!signatures.TryGetValue(method.MethodId, out var offered) ||
                method.SignatureHash == 0 && !sameFingerprint)
                return false;
            // Typed declarations use the actual static codec policy. The richer
            // discovery projection is admissible only on the declared owner.
            if (method.SignatureHash != offered.NativeBinding &&
                (!sameFingerprint || method.SignatureHash != offered.SignatureHash))
                return false;
        }
        return true;
    }
}

internal sealed partial class SharpLinkServer
{
    // Hold only views of the existing request and response until bootstrap.
    // A peer can interleave optional and required declarations in any order.
    private readonly record struct RequiredHandshakeGrants(
        ReadOnlyMemory<HandshakeBinding> Declarations, ReadOnlyMemory<ContractBindAck> Grants)
    {
        internal void VerifyLocked(ServerPreparedBindings bindings)
        {
            for (var i = 0; i < Declarations.Length; i++)
            {
                ref readonly var item = ref Declarations.Span[i];
                if (item.Required && (!bindings.TryResolve(Grants.Span[i].BindingId, out var service) ||
                    !service.AcceptsCalls))
                    throw item.RequiredFailure(ContractBindStatus.Superseded);
            }
        }
    }

    private ContractBindAck[] BindHandshakeContracts(ServerConnectionState connection,
        in ProtocolV2HandshakeResponse response, ReadOnlyMemory<HandshakeBinding> declarations,
        out RequiredHandshakeGrants required)
    {
        required = default;
        var desired = declarations.Span;
        if (desired.IsEmpty)
            return [];
        var remaining = response.MaxFramePayloadBytes -
            ProtocolV2PayloadCodec.GetResponseBytes(response.CompressionProfile) - sizeof(ushort);
        var bindings = new ContractBindAck[desired.Length];
        var choices = ChooseHandshakeCanaries(connection, desired);
        var requiredEnd = 0;

        // One authenticated registry snapshot. The connection is already tracked
        // for retirement but has no request loop and is not visible as Ready.
        lock (_registryGate)
        {
            for (var i = 0; i < desired.Length; i++)
            {
                ref readonly var entry = ref desired[i];
                // An older empty contract can have a different fingerprint. Let normal
                // selection report Incompatible for that entry. Only a known fingerprint
                // could otherwise turn an empty offer into a fixed-size Bind for all routes.
                if (entry.Methods.Length == 0 && TryResolveGenerationLocked(entry.Bind, out var service)
                    && service.PreparedMethods.Count != 0 && service.AcceptsGenerationFingerprint(entry.Bind.Hash))
                    throw ProtocolV2FrameParser.Violation("Missing handshake method declarations.");
                var ack = SelectContractBindingLocked(connection, entry.Bind, entry.Methods, choices?[i]);
                if (entry.Required)
                {
                    if (ack.Status != ContractBindStatus.Bound)
                        throw entry.RequiredFailure(ack.Status);
                    requiredEnd = i + 1;
                }
                remaining -= ContractBindingWire.AckBytes +
                    (ack.Routes?.Length ?? 0) * ContractBindingWire.MethodRouteBytes;
                if (remaining < 0)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                        "Handshake results exceed the negotiated frame limit.");
                bindings[i] = ack;
            }
        }
        if (requiredEnd != 0 && (response.NegotiatedCapabilities & ProtocolV2Capabilities.ContractManifest) != 0)
            required = new(declarations[..requiredEnd], bindings);
        return bindings;
    }
}
