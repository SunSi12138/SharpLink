using System.Reflection;
using System.Runtime.Loader;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task TypedRouteSnapshotAndPendingPolicyUpdateStayWithTheirModuleGeneration()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var legacy = new FirstTypedModuleLegacyHold();
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .UseTcp(0, IPAddress.Loopback).AddInterceptor(legacy).RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) => ValueTask.FromResult(
                request.Payload.Span.SequenceEqual(NStudyAuthenticationPayload)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("typed-module"))
                    : SharpLinkAuthenticationResult.Reject())));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        using var clientCopy = new TypedModuleCopy("typed-client-contract");
        await using var client = NewNStudyClient(FixedGeneratedManifestSource.Empty, port, memoryName: null);
        using var original = new TypedModuleCopy("typed-original");
        using var replacement = new TypedModuleCopy("typed-replacement");
        using var resumeEnumeration = new ManualResetEventSlim();
        var enumerating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        IEnumerable<ISharpLinkTypedInterceptor<RpcEmptyRequest, int>> DelayedStages()
        {
            enumerating.TrySetResult();
            resumeEnumeration.Wait(ct);
            yield return original.CreateStage(1000);
        }

        Task<SharpLinkRuntimeConfigurationUpdateResult>? staleUpdate = null;
        try
        {
            Ensure(server.RegisterAssembly(original.Assembly).Succeeded &&
                   server.TryReplaceTypedInterceptors(original.Method, [original.CreateStage(10)]).Succeeded,
                "publish A and its exact generated binding");
            Ensure(client.RegisterAssembly(clientCopy.Assembly).Succeeded, "publish the Client's isolated wire contract");
            var contract = clientCopy.Assembly.GetType("SharpLink.TypedModuleFixture.ITypedModuleProbe", throwOnError: true)!;
            ValueTask<int> Read(PreparedGeneratedProxy proxy)
                => InvokeValueTaskAsync<int>(proxy.Service, contract, "ReadAsync", ct);

            await server.StartAsync(ct);
            await client.ConnectAsync(ct);
            var session = NStudyClientSession(client);
            Ensure(session.RemoteEndPoint is IPEndPoint &&
                   NStudyServerConnection(server).AuthenticationContext?.Subject == "typed-module",
                "a real authenticated TCP Session is in use");
            var first = CreatePreparedGeneratedProxy(client, contract);
            await first.PrepareAsync(ct);
            var admitted = Read(first).AsTask();
            await legacy.Hold.Registered.Task.WaitAsync(ct);
            Ensure(!admitted.IsCompleted && original.StageEntries == 0 && original.HandlerEntries == 0,
                "A is truly pending in legacy after admission and before entering typed or the handler");

            staleUpdate = Task.Run(() => server.TryReplaceTypedInterceptors(original.Method, DelayedStages()));
            await enumerating.Task.WaitAsync(ct);
            Ensure(!staleUpdate.IsCompleted, "A's policy enumerable is entered but cannot yet publish");

            var replacing = server.ReplaceAssemblyAsync(original.Assembly, replacement.Assembly,
                TimeSpan.FromSeconds(15), ct).AsTask();
            Ensure(!replacing.IsCompleted, "A still owns a physical invocation");
            var second = CreatePreparedGeneratedProxy(client, contract);
            await second.PrepareAsync(ct);
            await RequireTypedModulePolicyAsync(Read(second));
            Ensure(replacement.HandlerEntries == 0 &&
                   server.TryReplaceTypedInterceptors(replacement.Method, [replacement.CreateStage(20)]).Succeeded &&
                   await Read(second) == 21 && !admitted.IsCompleted,
                "B applies only its own policy while A is still gated");

            resumeEnumeration.Set();
            Ensure((await staleUpdate.WaitAsync(ct)).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.PublicationConflict,
                "enumerating an A update across the cut must not publish on B");
            Ensure(server.TryReplaceTypedInterceptors(original.Method, []).FailureCode ==
                   SharpLinkRuntimeConfigurationUpdateFailureCode.CandidateRejected,
                "A's token cannot remove B's policy, even with the same zero-payload signature");
            Ensure(original.StageEntries == 0, "A has not entered a typed stage while B serves");

            legacy.Hold.Release.TrySetResult();
            Ensure(await admitted.WaitAsync(ct) == 11, "A uses the policy captured before legacy, not B's policy");
            var retired = await replacing.WaitAsync(ct);
            Ensure(retired.Succeeded && retired.ReferencesReleased && original.StageEntries == 1 &&
                   original.HandlerEntries == 1 && original.Disposals == 1 && legacy.Hold.Consumptions == 1,
                "A keeps one physical owner through its original stage, handler and Call-DI disposal");

            await AwaitTypedModuleCollectionAsync(original.Unload(), ct);
            Ensure(await Read(second) == 21 && ReferenceEquals(session, NStudyClientSession(client)),
                "A collects without clearing stages, and B retains its policy on the original TCP Session");
            var unregistered = await server.UnregisterAssemblyAsync(replacement.Assembly, TimeSpan.FromSeconds(5), ct);
            Ensure(unregistered.ReferencesReleased, "unregister B without clearing its typed policy");
            await AwaitTypedModuleCollectionAsync(replacement.Unload(), ct);
        }
        finally
        {
            legacy.Hold.Release.TrySetResult();
            resumeEnumeration.Set();
            if (staleUpdate is { IsCompleted: false })
                await staleUpdate.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task RequireTypedModulePolicyAsync(ValueTask<int> call)
    {
        try { _ = await call; }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { return; }
        throw new InvalidOperationException("B invoked a previously protected method without a typed policy.");
    }

    private static async Task AwaitTypedModuleCollectionAsync(WeakReference reference, CancellationToken ct)
    {
        for (var i = 0; i < 40 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (reference.IsAlive)
                await Task.Delay(25, ct);
        }
        Ensure(!reference.IsAlive, "a retired module kept its collectible ALC alive");
    }

    private sealed class FirstTypedModuleLegacyHold : ISharpLinkServerInterceptor
    {
        private int _entered;
        internal RegisteredServerInterceptorHold Hold { get; } = new();

        public ValueTask InvokeAsync(SharpLinkServerInvocationContext call, SharpLinkServerInvocationDelegate next)
            => Interlocked.Exchange(ref _entered, 1) == 0 ? Hold.InvokeAsync(call, next) : next(call);
    }

    // Do not reference the fixture from the test assembly: its generated bootstrap would expose
    // a Default-ALC manifest to unrelated runtime builders in this test process.
    private sealed class TypedModuleCopy(string name) : IDisposable
    {
        private AssemblyLoadContext? _context = new(name, isCollectible: true);
        private Assembly? _assembly;
        internal Assembly Assembly => _assembly ??= _context!.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "SharpLink.TypedModuleFixture.dll"));
        private Type Service => Assembly.GetType("SharpLink.TypedModuleFixture.TypedModuleProbe", throwOnError: true)!;
        internal SharpLinkTypedMethod<RpcEmptyRequest, int> Method => Read<SharpLinkTypedMethod<RpcEmptyRequest, int>>("Method");
        internal int StageEntries => Read<int>("StageEntries");
        internal int HandlerEntries => Read<int>("HandlerEntries");
        internal int Disposals => Read<int>("Disposals");

        internal ISharpLinkTypedInterceptor<RpcEmptyRequest, int> CreateStage(int adjustment)
            => (ISharpLinkTypedInterceptor<RpcEmptyRequest, int>)Service.GetMethod("CreateStage")!
                .Invoke(null, [adjustment])!;

        private T Read<T>(string property) => (T)Service.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal WeakReference Unload()
        {
            var context = _context ?? throw new ObjectDisposedException(nameof(TypedModuleCopy));
            var reference = new WeakReference(context);
            _assembly = null;
            _context = null;
            context.Unload();
            return reference;
        }

        public void Dispose()
        {
            if (_context is not null)
                _ = Unload();
        }
    }
}
