using System.Reflection;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task MixedDynamicDuplexWaitsForBothPhysicalOwners()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var weak = await RetireMixedDuplexAsync(budget.Token)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var attempt = 0; weak.IsAlive && attempt < 24; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weak.IsAlive)
                await Task.Delay(25, budget.Token);
        }
        Ensure(!weak.IsAlive, "the old duplex Client load context collects once both owners exit");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RetireMixedDuplexAsync(CancellationToken ct)
    {
        var clock = new ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock);
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var serverLoad = new PluginLoadContext("duplex-physical-server", directory);
        var clientLoad = new PluginLoadContext("duplex-physical-client-r1", directory);
        try
        {
            var serverAssembly = serverLoad.LoadFromAssemblyPath(path);
            var clientAssembly = clientLoad.LoadFromAssemblyPath(path);
            Ensure(harness.Server.RegisterAssembly(serverAssembly).Succeeded &&
                harness.Client.RegisterAssembly(clientAssembly).Succeeded, "generated TCP duplex endpoints register");
            const string fixture = "SharpLink.CodecPublicationDrainProvider.";
            var contract = clientAssembly.GetType(fixture + "ILeaseDuplexProbe", true)!;
            var payload = clientAssembly.GetType(fixture + "FeedReading", true)!;
            await WaitForRemoteContractManifestAsync(harness.Client, contract);
            var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
            var module = GetDynamicModule(harness.Client, clientAssembly);
            var binding = clientAssembly.GetType(fixture + "ILeaseDuplexProbeSharpLinkMethods", true)!
                .GetProperty("ExchangeAsync", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            var exercise = typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(CheckMixedDuplexOwnersAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(binding.GetType().GetGenericArguments()[0], payload);
            await ((Task)exercise.Invoke(null,
                [harness.Client, clientAssembly, binding, proxy, contract, module, clock, ct])!).ConfigureAwait(false);
            return new WeakReference(clientLoad);
        }
        finally
        {
            harness.Client.ReplaceInterceptors([]);
            clientLoad.Unload();
            serverLoad.Unload();
        }
    }

    private static async Task CheckMixedDuplexOwnersAsync<TRequest, TReading>(ISharpLinkClient client,
        Assembly assembly, SharpLinkTypedMethod<TRequest, IAsyncEnumerable<TReading>> binding, object proxy,
        Type contract, SharpLinkDynamicModule module, ManualTimeProvider clock, CancellationToken ct)
    {
        var logical = (ISharpLinkClientDrainInspector)client;
        var legacy = new DuplexLeaseLegacyStage();
        var typed = new DuplexLeaseTypedStage<TRequest, TReading>();
        var local = client.GetLocalContract(assembly, binding.Descriptor.ContractId);
        client.ReplaceInterceptors([legacy]);
        Ensure(client.TryReplaceTypedInterceptors(local, binding, [typed]).Succeeded, "typed and legacy are both installed");
        var producer = new HeldClientPhysicalStage();
        var decoderPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDecoder = new ManualResetEventSlim();
        var producerExits = 0;
        var decoderExits = 0;
        var pause = FeedType(assembly, "FeedReadingCodec").GetProperty("BeforeDecodeReturns")!;
        pause.SetValue(null, (Action<int>)(value =>
        {
            Ensure(value == 22, "the blocked decoder sees the real server's doubled value");
            decoderPaused.SetResult();
            releaseDecoder.Wait(ct);
            Interlocked.Increment(ref decoderExits);
        }));

        var stream = (IAsyncEnumerable<TReading>)contract.GetMethod("ExchangeAsync")!
            .Invoke(proxy, [Input(), ct])!;
        await using var reader = stream.GetAsyncEnumerator(ct);
        try
        {
            var move = reader.MoveNextAsync().AsTask();
            await Task.WhenAll(producer.Attached.Task, decoderPaused.Task).WaitAsync(ct);
            Ensure(!move.IsCompleted && module.RemainingStreams == 2 && logical.ActiveCallCount == 1 &&
                legacy.Calls == 1 && typed.Calls == 1, "both real duplex owners and both policies are live");
            Console.WriteLine("mixed-duplex: wire decode=22, both gates pending, module streams=2, logical calls=1, legacy/typed=1/1");

            clock.Advance(TimeSpan.FromSeconds(13));
            try
            {
                _ = await move.WaitAsync(ct);
                throw new InvalidOperationException("mixed duplex must publish DeadlineExceeded");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            Ensure(logical.ActiveCallCount == 0 && module.RemainingStreams == 2 && producerExits == 0 && producer.ConsumedCount == 0 && decoderExits == 0,
                "logical deadline cannot release either physically blocked owner");
            var retirement = client.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(12), ct).AsTask();
            await WaitForNStudyAsync(() => module.State != SharpLinkDynamicModuleState.Running || retirement.IsCompleted, ct);
            Ensure(!retirement.IsCompleted && module.RemainingStreams == 2, "retirement still waits for both physical owners");
            Console.WriteLine("mixed-duplex: DeadlineExceeded, module streams=2, logical calls=0, retire pending");

            producer.Publish();
            await WaitForNStudyAsync(() => module.RemainingStreams == 1, ct);
            Ensure(Volatile.Read(ref producerExits) == 1 && producer.ConsumedCount == 1 && Volatile.Read(ref decoderExits) == 0 &&
                !retirement.IsCompleted, "producer exits once; the still-blocked decoder keeps the old module registered");
            Console.WriteLine("mixed-duplex: producer exited, module streams=1, decoder/retirement pending");

            releaseDecoder.Set();
            var result = await retirement.WaitAsync(ct);
            Ensure(result.ReferencesReleased && module.RemainingStreams == 0 &&
                Volatile.Read(ref decoderExits) == 1 && !HasLocalProxyDescriptor(client, contract) &&
                !GetClientAssemblyRegistry(client).DynamicModules.ContainsKey(assembly),
                "only the last physical exit releases references and removes the module and proxy");
            Console.WriteLine("mixed-duplex: decoder exited, module streams=0, registry released");
        }
        finally
        {
            producer.Publish();
            releaseDecoder.Set();
            pause.SetValue(null, null);
        }

        async IAsyncEnumerable<TReading> Input()
        {
            try
            {
                yield return (TReading)Activator.CreateInstance(typeof(TReading), 11)!;
                _ = await producer.Value.ConfigureAwait(false);
            }
            finally { Interlocked.Increment(ref producerExits); }
        }
    }

    private sealed class DuplexLeaseTypedStage<TRequest, TReading>
        : ISharpLinkTypedInterceptor<TRequest, IAsyncEnumerable<TReading>>
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<IAsyncEnumerable<TReading>> InvokeAsync(
            SharpLinkTypedInvocation<TRequest, IAsyncEnumerable<TReading>> invocation,
            SharpLinkTypedNext<TRequest, IAsyncEnumerable<TReading>> next)
        {
            Interlocked.Increment(ref _calls);
            return next.InvokeAsync();
        }
    }

    private sealed class DuplexLeaseLegacyStage : ISharpLinkClientInterceptor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext invocation, SharpLinkClientInvocationDelegate next)
        {
            Interlocked.Increment(ref _calls);
            return next(invocation);
        }
    }
}
