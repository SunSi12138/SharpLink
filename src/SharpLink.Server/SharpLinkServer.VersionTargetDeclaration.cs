namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private async ValueTask HandleVersionTargetDeclarationAsync(ServerConnectionState connection, ulong operation,
        WireVersionTargetDeclaration declaration, CancellationToken ct)
    {
        var session = connection.Session;
        var reply = session.AcceptVersionTargetDeclarationOperation(operation)
            ? ObserveDeclaredVersionTarget(connection, declaration)
            : new WireVersionTargetDeclarationReply(declaration, ReadVersionSessionAuthority(connection),
                WireVersionTargetStatus.NotReady, default);
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await session.SendVersionTargetDeclarationReplyAsync(operation, reply, budget.Token).ConfigureAwait(false);
    }

    private WireVersionTargetDeclarationReply ObserveDeclaredVersionTarget(ServerConnectionState connection,
        WireVersionTargetDeclaration declaration)
    {
        var authority = ReadVersionSessionAuthority(connection);
        var reply = new WireVersionTargetDeclarationReply(declaration, authority, WireVersionTargetStatus.NotReady, default);
        var now = connection.AuthenticationContext?.ExpiresAt.HasValue == true ? SampleVersionAuthenticationTime() : null;
        lock (_registryGate)
        {
            if (CurrentState != ServerState.Running || connection.LifecycleState != ServerConnectionLifecycleState.Ready ||
                connection.AuthenticationContext is not { } auth || auth.IsExpired(now))
                return reply;

            var mode = VersionCoordinationMode;
            if (mode == VersionCoordinationPolicy.Disabled)
                return reply with { Status = WireVersionTargetStatus.Disabled };
            if (!Volatile.Read(ref _services).TryGetValue(declaration.Contract, out var service))
                return reply with { Status = WireVersionTargetStatus.Missing };
            if (service.RegisteredContractFingerprint != declaration.Hash)
                return reply with { Status = WireVersionTargetStatus.Incompatible };
            if (!service.AcceptsCalls || !connection.Session.MayBindVersionTarget(service.VersionTarget))
                return reply;
            if (mode != VersionCoordinationPolicy.Automatic)
                return reply with { Status = WireVersionTargetStatus.ApprovalRequired };

            // Observation only: never Install, Stage, open admission, or run an application callback.
            // An exact ordinary Bind still has to check this publication on the same Session.
            return reply with { Status = WireVersionTargetStatus.Observed, Target = service.VersionTarget };
        }
    }
}
