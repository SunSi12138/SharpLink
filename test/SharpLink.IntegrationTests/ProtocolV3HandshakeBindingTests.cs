namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments("implicit", 1)]
    [Arguments("disabled", 0)]
    [Arguments("declared", 2)]
    public async Task StrictProxyOnlySuppressesItsOwnImplicitHandshakeGrant(string mode, int expectedGrants)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<ITestService>().EnableService<ICompressionService>().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        var dialer = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port);
        if (mode != "implicit")
            dialer.DisableImplicitContractBinding();
        if (mode == "declared")
            dialer.RequireContract<ITestService>().RegisterContract<ICompressionService>();
        await using var client = (SharpLinkClient)dialer.Build();
        var strict = client.CreateProxy<ITestService>(new RpcProxyOptions { RequireExplicitPreparation = true });
        await client.ConnectAsync(guard.Token);
        var session = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        Ensure(session.PreparedBindingCount == expectedGrants, "only eligible contracts prebound");
        var before = session.ContractBindOperationForDiagnostics;
        try
        {
            _ = await strict.Service.AddAsync(20, 22);
            throw new InvalidOperationException("An unprepared strict proxy dispatched.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
        Ensure(session.ContractBindOperationForDiagnostics == before, "strict calls cannot initiate binding");

        Ensure(await client.GetProxy<ICompressionService>().EchoBytesAsync([42]) is [42],
            "a separate proxy retains automatic dispatch");
        Ensure(session.ContractBindOperationForDiagnostics == before + (mode == "disabled" ? 1UL : 0UL),
            "implicit and declared grants remain available to other proxies");
        await strict.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        Ensure(await strict.Service.AddAsync(20, 22) == 42 &&
            session.ContractBindOperationForDiagnostics == before + (ulong)(2 - expectedGrants),
            "explicit preparation reuses the declared grant or sends one bind");
    }

    [Test]
    [Arguments(256)]
    [Arguments(1)]
    [Arguments(0)]
    public async Task EveryReadySessionShouldAlreadyOwnItsRequiredRoutes(int maximum)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<ITestService>().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseTcp("127.0.0.1", port)
            .UseProtocol(options => options.MaxHandshakeBindEntries = maximum)
            .UseConnectionPool(options => { options.MaxConnections = 2; options.MinConnections = 2; })
            .RegisterContract<ICompressionService>()
            .RegisterContract<ITestService>().RequireContract<ITestService>().RegisterContract<ITestService>()
            .Build();
        await client.ConnectAsync(guard.Token);
        var sessions = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections");
        Ensure(sessions.Length == 2, "both sessions ready");
        var expectedOperations = maximum == 256 ? 0UL : 1UL;
        foreach (var connection in sessions)
        {
            Ensure(connection.Session.PreparedBindingCount == 1 &&
                connection.Session.ContractBindOperationForDiagnostics == expectedOperations,
                "required route ready, absent optional service skipped, duplicate declarations coalesced");
        }

        var service = client.CreateProxy<ITestService>().Service;
        Ensure(await service.AddAsync(21, 21) == 42, "first call needs no explicit preparation");
        Ensure(sessions.All(connection => connection.Session.ContractBindOperationForDiagnostics == expectedOperations),
            "the first call must reuse an installed route");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task EmptyHandshakeDeclarationsMustNotGrantUndeclaredRoutes(bool required, bool sameFingerprint)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<ITestService>().EnableService<ICompressionService>().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseTcp("127.0.0.1", port)
            .RequireContract<ITestService>().RegisterContract<ICompressionService>().Build();

        // Model the offer from an older assembly where the second interface had no
        // methods. The current assembly cannot contain both revisions of that type.
        var offers = ReadCreditTestField<HandshakeBinding[]>(client, "_handshakeBindings");
        var index = Array.FindIndex(offers, static item => !item.Required);
        var entry = offers[index];
        var hash = entry.Bind.Hash;
        offers[index] = entry with
        {
            Bind = entry.Bind with { Hash = sameFingerprint ? hash : new RpcHash128(hash.High ^ 1UL, hash.Low | 1UL) },
            Methods = [],
            Required = required
        };

        if (required || sameFingerprint)
        {
            var failure = await CaptureExceptionAsync(client.ConnectAsync(guard.Token).AsTask());
            var expected = sameFingerprint ? SharpLinkErrorCode.ProtocolViolation : SharpLinkErrorCode.FailedPrecondition;
            Ensure(failure is SharpLinkException error && error.Code == expected && client.ReadyConnectionCount == 0,
                "a missing declaration for a known fingerprint differs from an incompatible required contract");
            return;
        }

        await client.ConnectAsync(guard.Token);
        var session = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        Ensure(session.PreparedBindingCount == 1 && await client.GetProxy<ITestService>().AddAsync(17, 25) == 42 &&
            session.ContractBindOperationForDiagnostics == 0,
            "an optional empty declaration cannot discard another grant or acquire new methods");
    }

    [Test]
    [Arguments(600, SharpLinkProtocolOptions.MinMaxFramePayloadBytes, 1)]
    [Arguments(1536, SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes, 2)]
    public async Task AuthenticationAndRequiredBindingsShareTheBootstrapBudget(
        int credentialBytes, int serverLimit, int expectedBinds)
    {
        // With a 600-byte credential, only ITestService fits alongside the
        // base request. A credential larger than the minimum legal frame
        // leaves no piggyback space but must still reach a capable peer.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var credential = Enumerable.Repeat((byte)0x5a, credentialBytes).ToArray();
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .EnableService<ITestService>().EnableService<ICompressionService>()
            .UseTcp(0, IPAddress.Loopback)
            .UseProtocol(options => options.MaxFramePayloadBytes = serverLimit)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual(credential)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("budget"))
                    : SharpLinkAuthenticationResult.Reject())))
            .RequireAuthentication();
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseTcp("127.0.0.1", port)
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(credential)))
            .RequireContract<ITestService>().RequireContract<ICompressionService>().Build();

        await client.ConnectAsync(guard.Token);
        var session = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        Ensure(session.NegotiatedMaxFramePayloadBytes == serverLimit && session.PreparedBindingCount == 2 &&
               session.ContractBindOperationForDiagnostics == (ulong)expectedBinds,
            "required declarations beyond the bootstrap budget bind before readiness");
        Ensure(await client.GetProxy<ITestService>().AddAsync(17, 25) == 42 &&
               await client.GetProxy<ICompressionService>().EchoBytesAsync([42]) is [42] &&
               session.ContractBindOperationForDiagnostics == (ulong)expectedBinds,
            "both required routes are usable without additional binds");
    }

    [Test]
    [Arguments(false, 256)]
    [Arguments(false, 0)]
    [Arguments(true, 256)]
    public async Task AuthenticationShouldPrecedeRequiredContractFailure(bool rejectAuthentication, int maximum)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var authentications = 0;
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .UseTcp(0, IPAddress.Loopback)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) =>
            {
                Interlocked.Increment(ref authentications);
                Ensure(request.Payload.Span.SequenceEqual(new byte[] { 3, 7, 8 }), "opaque credential boundary");
                return ValueTask.FromResult(rejectAuthentication
                    ? SharpLinkAuthenticationResult.Reject()
                    : SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("test-peer")));
            })).RequireAuthentication();
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 3, 7, 8 })))
            .UseTcp("127.0.0.1", port)
            .UseProtocol(options => options.MaxHandshakeBindEntries = maximum)
            .RequireContract<ITestService>().RegisterContract<ITestService>().DisableImplicitContractBinding().Build();
        _ = client.CreateProxy<ITestService>(new RpcProxyOptions { RequireExplicitPreparation = true });
        var failure = await CaptureExceptionAsync(client.ConnectAsync(guard.Token).AsTask());
        var expected = rejectAuthentication ? SharpLinkErrorCode.AuthenticationRejected : SharpLinkErrorCode.FailedPrecondition;
        Ensure(failure is SharpLinkException error && error.Code == expected, "authenticate before required binding");
        Ensure(authentications == 1 && client.ReadyConnectionCount == 0, "a rejected handshake never becomes ready");
    }

    [Test]
    public async Task APreviousMajorShouldReceiveAnExplicitErrorBeforeAuthentication()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var authentications = 0;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
            {
                Interlocked.Increment(ref authentications);
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Reject());
            }));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, guard.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0x89 }, guard.Token);
        var header = new byte[ProtocolV3Constants.HeaderBytes];
        await stream.ReadExactlyAsync(header, guard.Token);
        Ensure(header[0] == ProtocolV3Constants.Magic && header[1] == (byte)ProtocolV2FrameType.HandshakeResponse &&
            (header[2] & (byte)ProtocolV2FrameFlags.Error) != 0, "v3 handshake rejection");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        Ensure(length is > 0 and < 1024, "bounded version rejection message");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, guard.Token);
        var error = ProtocolV2PayloadCodec.ReadError(new ReadOnlySequence<byte>(payload),
            (ProtocolV2FrameFlags)header[2], 1024);
        Ensure(error.Code == SharpLinkErrorCode.Unimplemented && authentications == 0,
            "unsupported major rejected on first byte");
    }
}
