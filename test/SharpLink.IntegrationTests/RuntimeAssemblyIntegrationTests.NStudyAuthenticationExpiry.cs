using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyExpiredAuthenticatedCallDoesNotActivateTheService(string transport)
    {
        TimeProvider clock = UseRealTimerControl ? TimeProvider.System : new ManualTimeProvider();
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            VerifyNStudyAuthenticationExpiryAsync,
            configureServer: builder =>
            {
                if (!UseRealTimerControl)
                    builder.UseTimeProvider(clock);
                builder.UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
                    ValueTask.FromResult(request.Payload.Span.SequenceEqual(NStudyAuthenticationPayload)
                        ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(
                            "n-validation", expiresAt: clock.GetUtcNow().AddSeconds(3)))
                        : SharpLinkAuthenticationResult.Reject())));
            });
    }

    private static async Task VerifyNStudyAuthenticationExpiryAsync(NStudyCoordinationFixture fixture,
        NStudyTrace trace, CancellationToken ct)
    {
        var (server, contracts, _, _, originalType, _, first, _, createClient) = fixture;
        var (client, session, peer, binding, b, receiver, _) = first;
        var identity = peer.AuthenticationContext ?? throw new InvalidOperationException("Expected an authenticated peer.");
        var clock = NStudyTimerClock(peer.Session);
        bool IsExpired() => clock is null ? identity.IsExpired() : identity.IsExpired(clock.GetUtcNow());
        Ensure(identity.ExpiresAt.HasValue && !IsExpired() && NStudyCount(originalType, "Created") == 0,
            "ordinary Prepare succeeds with a valid credential and no business activation");
        var observe = new NStudyDelayedNoticeCounter(binding.Contract);
        server.TryReplaceInterceptors([observe]).RequirePublished();
        trace.Record("BoundWhileCredentialIsValidWithoutServiceActivation", binding, b);

        if (clock is not null)
        {
            clock.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromTicks(1));
            Ensure(!IsExpired(), "the original credential is valid until its exact expiry");
            clock.Advance(TimeSpan.FromTicks(1));
        }
        await WaitForNStudyAsync(IsExpired, ct);
        try
        {
            _ = await InvokeValueTaskAsync<int>(receiver.Service, contracts.ContractType, "UnaryAsync", 4, ct);
            throw new InvalidOperationException("Expired authenticated call must not succeed.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthenticationExpired) { }

        var count = NStudyCount(originalType, "Created");
        Ensure(count == 0 && observe.Calls == 0 &&
               session.CapturePreparedBinding(b.Contract) == b.BindingId &&
               ReferenceEquals(NStudyClientSession(client), session),
            $"credential expiry must reject before creating the original service or running an interceptor (created={count})");
        trace.Record("ExpiredAuthenticatedCallRefusesBeforeCreatingTheOriginalService", binding, b);

        await using var fresh = createClient();
        Ensure(fresh.RegisterAssembly(contracts.ContractAssembly).Succeeded, "the same local contract is available on a fresh connection");
        await fresh.ConnectAsync(ct);
        var (sibling, siblingBind) = await PrepareNStudySiblingAsync(fresh, b.Contract, ct);
        var ready = CreateNStudyExactGenerated(fresh, contracts.ContractType);
        var freshBind = await ready.PrepareExact(new(siblingBind.Authority, binding.Contract, binding.Hash, binding.Target),
            TimeSpan.FromSeconds(5), ct);
        Ensure(freshBind.Authority != binding.Authority && freshBind.Target == binding.Target &&
               await InvokeValueTaskAsync<int>(ready.Service, contracts.ContractType, "UnaryAsync", 5, ct) == 6 &&
               await sibling.TouchAsync(5, ct) == 105 &&
               NStudyCount(originalType, "Created") == 1 && observe.Calls == 1,
            "a newly authenticated normal Session with its own Prepare is the only one to create the original service");
        trace.Record("FreshCredentialAllowsNormalPreparedBusiness", freshBind, siblingBind);
    }
}
