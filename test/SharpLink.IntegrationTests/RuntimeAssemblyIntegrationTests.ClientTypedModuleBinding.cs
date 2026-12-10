namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public Task ClientRejectsPublishingTypedStagesFromAnotherModuleGeneration()
        => ClientRejectsForeignTypedBindingAsync(clear: false);

    [Test]
    [NotInParallel]
    public Task ClientRejectsClearingTypedStagesFromAnotherModuleGeneration()
        => ClientRejectsForeignTypedBindingAsync(clear: true);

    private static async Task ClientRejectsForeignTypedBindingAsync(bool clear)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var serverCopy = new TypedModuleCopy("client-binding-server");
        using var previous = new TypedModuleCopy("client-binding-previous");
        using var current = new TypedModuleCopy("client-binding-current");
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .UseTcp(0, IPAddress.Loopback).RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) => ValueTask.FromResult(
                request.Payload.Span.SequenceEqual(NStudyAuthenticationPayload)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("typed-binding"))
                    : SharpLinkAuthenticationResult.Reject())));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = NewNStudyClient(FixedGeneratedManifestSource.Empty, port, memoryName: null);

        var oldMethod = previous.Method;
        var method = current.Method;
        const string contractName = "SharpLink.TypedModuleFixture.ITypedModuleProbe";
        var oldContract = previous.Assembly.GetType(contractName, throwOnError: true)!;
        var contract = current.Assembly.GetType(contractName, throwOnError: true)!;
        Ensure(oldMethod.Descriptor == method.Descriptor &&
               !ReferenceEquals(oldContract, contract),
            "same-version bindings share the wire descriptor but not the CLR contract");
        Ensure(server.RegisterAssembly(serverCopy.Assembly).Succeeded &&
               client.RegisterAssembly(previous.Assembly).Succeeded, "register the original contract");
        var replaced = await client.ReplaceAssemblyAsync(previous.Assembly, current.Assembly, TimeSpan.FromSeconds(5), ct);
        Ensure(replaced.Succeeded && replaced.ReferencesReleased, "publish the replacement CLR registration");

        var local = client.GetLocalContract(current.Assembly, method.Descriptor.ContractId);
        Ensure(client.TryReplaceTypedInterceptors(local, method, [current.CreateStage(20)]).Succeeded,
            "set the replacement's policy with its own binding");
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = CreatePreparedGeneratedProxy(client, contract);
        await proxy.PrepareAsync(ct);

        ValueTask<int> ReadAsync() => InvokeValueTaskAsync<int>(proxy.Service, contract, "ReadAsync", ct);

        Ensure(await ReadAsync() == 21, "the replacement policy runs over generated TCP");
        ISharpLinkTypedInterceptor<RpcEmptyRequest, int>[] wrongStages = clear ? [] : [previous.CreateStage(100)];
        var rejected = false;
        try { _ = client.TryReplaceTypedInterceptors(local, oldMethod, wrongStages); }
        catch (ArgumentException error) when (error.ParamName == "method") { rejected = true; }

        Ensure(rejected && await ReadAsync() == 21 && previous.StageEntries == 0,
            "a foreign binding does not change the replacement's installed policy");
        Ensure(client.TryReplaceTypedInterceptors(local, method, []).Succeeded && await ReadAsync() == 1,
            "the replacement's own binding can clear its policy");
    }
}
