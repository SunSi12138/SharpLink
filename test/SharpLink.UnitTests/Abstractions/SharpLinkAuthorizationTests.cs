namespace SharpLink.UnitTests.Abstractions;

public class SharpLinkAuthorizationTests
{
    [Test]
    public void CallContextSnapshotShouldNotExposeAbsoluteDeadline()
    {
        Ensure(
            typeof(SharpLinkCallContextSnapshot).GetProperty("Deadline") is null,
            "2.0 call context must not expose a wall-clock Deadline compatibility projection");
    }

    [Test]
    public async Task ExplicitGuardsShouldKeepIndependentValuesAcrossAwait()
    {
        var outer = new SharpLinkCallContextSnapshot("outer", new SharpLinkAuthenticationContext(tenantId: "outer"), default, TimeProvider.System).Call;
        var inner = new SharpLinkCallContextSnapshot("inner", new SharpLinkAuthenticationContext(tenantId: "inner"), default, TimeProvider.System).Call;
        await Task.Yield();
        SharpLinkAuthorization.RequireTenant(in outer, "outer");
        SharpLinkAuthorization.RequireTenant(in inner, "inner");
        try
        {
            SharpLinkAuthorization.GetRequiredAuthentication(default);
            throw new Exception("Missing identity accepted.");
        }
        catch (SharpLinkException ex)
        {
            Ensure(ex.Code == SharpLinkErrorCode.AuthenticationRejected, "a default call has no authority");
        }
        SharpLinkAuthorization.RequireTenant(in outer, "outer");
    }

    [Test]
    public void UserConstructedSnapshotsAreNotServerIdentities()
    {
        var data = new SharpLinkCallContextSnapshot("local", new SharpLinkAuthenticationContext(tenantId: "local"));
        Ensure(data.Authentication?.TenantId == "local" && data.Call.SessionId is null, "data-only snapshot");
        try
        {
            SharpLinkAuthorization.RequireTenant(data.Call, "local");
            throw new Exception("Expected a server-supplied identity.");
        }
        catch (SharpLinkException ex)
        {
            Ensure(ex.Code == SharpLinkErrorCode.AuthenticationRejected, "requires bound invocation");
        }
    }

    [Test]
    public void RequireScopeShouldReturnAuthenticationWhenScopeExists()
    {
        var authentication = new SharpLinkAuthenticationContext(
            subject: "user-42",
            tenantId: "tenant-a",
            scopes: ["rpc.read"]);

        var call = new SharpLinkCallContextSnapshot("session-1", authentication, default, TimeProvider.System).Call;
        var resolved = SharpLinkAuthorization.RequireScope(in call, "rpc.read");

        Ensure(ReferenceEquals(authentication, resolved), "scope guard should return original authentication context");
    }

    [Test]
    public void RequireTenantShouldThrowAuthorizationDeniedWhenTenantDiffers()
    {
        var authentication = new SharpLinkAuthenticationContext(tenantId: "tenant-a");
        var call = new SharpLinkCallContextSnapshot("session-1", authentication, default, TimeProvider.System).Call;

        try
        {
            SharpLinkAuthorization.RequireTenant(in call, "tenant-b");
            throw new Exception("expected RequireTenant to throw");
        }
        catch (SharpLinkException ex)
        {
            Ensure(ex.Code == SharpLinkErrorCode.AuthorizationDenied, "tenant guard error code");
        }
    }

    [Test]
    public void RequireActiveTokenShouldThrowAuthenticationExpiredWhenExpired()
    {
        var authentication = new SharpLinkAuthenticationContext(
            expiresAt: new DateTimeOffset(2026, 4, 19, 12, 0, 0, TimeSpan.Zero));
        var call = new SharpLinkCallContextSnapshot("session-1", authentication, default, TimeProvider.System).Call;

        try
        {
            SharpLinkAuthorization.RequireActiveToken(in call, new DateTimeOffset(2026, 4, 19, 12, 0, 1, TimeSpan.Zero));
            throw new Exception("expected RequireActiveToken to throw");
        }
        catch (SharpLinkException ex)
        {
            Ensure(ex.Code == SharpLinkErrorCode.AuthenticationExpired, "expiry guard error code");
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
