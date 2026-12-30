namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReverseEndpointsIgnorePluginGenerationsLoadedAfterBuild(bool overlap)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await server.StartAsync(ct);

        var retired = await ConnectWithLatePluginsAsync(server, client, ready.Task, overlap, ct)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var attempt = 0; retired.AnyAlive && attempt < 40; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (retired.AnyAlive)
                await Task.Delay(25, ct);
        }
        Ensure(!retired.AnyAlive, $"live reverse endpoints retained {retired.AliveNames}");
        var peer = await ready.Task;
        Ensure(await peer.GetProxy<IConnectionBehaviorService>().PingAsync(41) == 42 &&
               await client.GetProxy<IConnectionBehaviorService>().PingAsync(42) == 43,
            "both directions remain usable on the original session after plugin collection");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> ConnectWithLatePluginsAsync(
        ISharpLinkServer server, ISharpLinkClient client, Task<IPeerSession> ready, bool overlap, CancellationToken ct)
    {
        // Each endpoint can register one generation. A process-wide snapshot during the
        // reverse handshake would see both generations claiming the same contract ID.
        using var first = PluginBundle.Load("late-dialer", loadService: false);
        using var second = overlap ? PluginBundle.Load("late-listener", loadService: false) : null;
        Ensure(client.RegisterAssembly(first.ContractAssembly).Succeeded, "register the late dialer generation");
        if (second is not null)
            Ensure(server.RegisterAssembly(second.ContractAssembly).Succeeded, "register the late listener generation");
        Ensure(IsCatalogued(first) && (second is null || IsCatalogued(second)),
            "all late generations must be visible in the process catalog before the handshake");

        await client.ConnectAsync(ct);
        var peer = await ready.WaitAsync(ct);
        Ensure(await peer.GetProxy<IConnectionBehaviorService>().PingAsync(1) == 2,
            "the reverse handshake and call succeed while the unrelated plugins are loaded");

        var retired = new TrackedWeakReferences();
        var timeout = TimeSpan.FromSeconds(5);
        Ensure((await client.UnregisterAssemblyAsync(first.ContractAssembly, timeout, ct)).ReferencesReleased,
            "the dialer released its registration");
        retired.Add("dialer plugin", first.Unload());
        if (second is not null)
        {
            Ensure((await server.UnregisterAssemblyAsync(second.ContractAssembly, timeout, ct)).ReferencesReleased,
                "the listener released its registration");
            retired.Add("listener plugin", second.Unload());
        }
        return retired;

        static bool IsCatalogued(PluginBundle plugin) => SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Any(manifest => ReferenceEquals(manifest.OwnerAssembly, plugin.ContractAssembly));
    }
}
