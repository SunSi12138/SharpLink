namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal async Task<WireVersionTargetDeclarationReply> DeclareVersionTargetCoreAsync(Type localContract, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(localContract);
        RequireVersionTargetDeclarationsEnabled(ct);
        if (!_assemblyRegistry.CaptureProxySnapshot().TryGetValue(localContract, out var registration))
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "No actual local dynamic contract for the declaration.");
        return await DeclareVersionTargetOnConnectionAsync(registration, ct).ConfigureAwait(false);
    }

    internal async ValueTask<SharpLinkVersionDeclarationResult> DeclareVersionTargetAsync(
        RpcLocalContract localContract, CancellationToken ct, SharpLinkVersionConnection? selector = null)
    {
        ArgumentNullException.ThrowIfNull(localContract);
        RequireVersionTargetDeclarationsEnabled(ct);
        var registration = _assemblyRegistry.ResolvePreparedLocalContract(localContract);
        return VersionCoordinationProjection.ToDeclaration(await DeclareVersionTargetOnConnectionAsync(registration, ct, selector).ConfigureAwait(false));
    }

    private async Task<WireVersionTargetDeclarationReply> DeclareVersionTargetOnConnectionAsync(
        ClientProxyRegistration registration, CancellationToken ct, SharpLinkVersionConnection? selector = null)
    {
        if (registration.Module is not { } module || !module.TryAcquire(stream: false, out var use))
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "No actual local dynamic contract for the declaration.");

        using (use)
        {
            var connection = selector is null ? RequireSingleVersionConnection() : RequireVersionConnection(selector);
            var declaration = new WireVersionTargetDeclaration(registration.Descriptor.ContractId, registration.AssemblyFingerprint,
                new(module.VersionRegistration, module.VersionPublication));
            var reply = await connection.Session.DeclareVersionTargetCoreAsync(declaration, ct).ConfigureAwait(false);
            if ((selector is null
                    ? !ReferenceEquals(RequireSingleVersionConnection(), connection)
                    : !IsPreparationConnectionCurrent(connection)) ||
                !_assemblyRegistry.CaptureProxySnapshot().TryGetValue(registration.Descriptor.ContractType, out var current) ||
                !ReferenceEquals(registration, current) || module.State != SharpLinkDynamicModuleState.Running)
                throw PreparedBindingSite.Unavailable();
            return reply;
        }
    }

    private void RequireVersionTargetDeclarationsEnabled(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (VersionCoordinationMode == VersionCoordinationPolicy.Disabled)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Local policy has disabled target declarations.");
    }
}
