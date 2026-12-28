using System.Collections.Frozen;
using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkMultiClusterMutationControlTests : SharpLinkMultiClusterClientTestBase
{
    [Test]
    public async Task RootOnlyClientGetsTypedRejectionWithoutConfiguration()
    {
        ISharpLinkMultiClusterClient client = new RootOnlyClient();
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var callbacks = 0;
        Action<SharpLinkClientBuilder> configure = _ => callbacks++;
        Action<SharpLinkMultiClusterSlotOptions> configureSlot = _ => callbacks++;

        Ensure((await client.AddClusterAsync("orders", configure, configureSlot)) is
        { Succeeded: false, FailureCode: SharpLinkClusterMutationFailureCode.UnsupportedByImplementation },
            "an external root-only client receives an add-specific rejection");
        Ensure((await client.ReplaceClusterAsync("orders", configure, TimeSpan.Zero)) is
        {
            Succeeded: false, Published: false, ReferencesReleased: false, ForcedStop: false,
            FailureCode: SharpLinkClusterMutationFailureCode.UnsupportedByImplementation
        },
            "an unsupported replacement never claims publication or release");
        Ensure((await client.RemoveClusterAsync("orders", TimeSpan.Zero)) is
        {
            Succeeded: false, ReferencesReleased: false, ForcedStop: false,
            FailureCode: SharpLinkClusterMutationFailureCode.UnsupportedByImplementation
        },
            "an unsupported removal never claims successful unpublication or release");
        await EnsureThrows<ArgumentException>(async () =>
            await client.AddClusterAsync(default, configure, configureSlot, preCancelled.Token));
        await EnsureThrows<ArgumentOutOfRangeException>(async () =>
            await client.ReplaceClusterAsync("orders", configure, TimeSpan.FromSeconds(-1), preCancelled.Token));
        await EnsureThrows<OperationCanceledException>(async () =>
            await client.AddClusterAsync("orders", configure, configureSlot, preCancelled.Token));
        await EnsureThrows<OperationCanceledException>(async () =>
            await client.ReplaceClusterAsync("orders", configure, TimeSpan.Zero, preCancelled.Token));
        await EnsureThrows<OperationCanceledException>(async () =>
            await client.RemoveClusterAsync("orders", TimeSpan.Zero, preCancelled.Token));
        Ensure(callbacks == 0, "opt-out, invalid parameters and pre-cancellation never enter user configuration");
    }

    [Test]
    public async Task FacadeOwnsUnbuiltResourcesAcrossExpectedRejectionAndProviderFailure()
    {
        var provider = new ExternalMutationClient();
        ISharpLinkMultiClusterClient client = provider;
        var rejected = new ControlledMutationTransportFactory();
        var synchronousFailure = new ControlledMutationTransportFactory();
        var pendingFailure = new ControlledMutationTransportFactory();
        var defaultsFailure = new ControlledMutationTransportFactory();
        var userFailure = new ControlledMutationTransportFactory();
        var callbackCount = 0;
        var slotCount = 0;
        var result = await client.AddClusterAsync("orders", builder =>
        {
            Ensure(provider.DefaultsCalls == 1, "provider defaults are prepared before caller configuration");
            callbackCount++;
            builder.UseTransport(rejected);
        }, options =>
        {
            slotCount++;
            options.AllowDynamicContracts = true;
        });
        Ensure(result is { Succeeded: false, FailureCode: SharpLinkClusterMutationFailureCode.Busy } &&
            provider.AddCalls == 1 && provider.AllowsDynamicContracts &&
            callbackCount == 1 && slotCount == 1 && rejected.DisposeCount == 1,
            "the typed rejection returns unchanged and facade alone disposes the unbuilt child");

        var providerError = new InvalidOperationException("operation provider failed");
        provider.Replace = () => throw providerError;
        var fault = await CaptureExceptionAsync(client.ReplaceClusterAsync("orders",
            builder => builder.UseTransport(synchronousFailure), TimeSpan.Zero).AsTask());
        Ensure(ReferenceEquals(fault, providerError) && synchronousFailure.DisposeCount == 1,
            "a synchronous provider error is not reclassified; facade returns the unbuilt transport");

        var completion = new TaskCompletionSource<SharpLinkClusterReplacementResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Replace = () => new ValueTask<SharpLinkClusterReplacementResult>(completion.Task);
        var pending = client.ReplaceClusterAsync("orders",
            builder => builder.UseTransport(pendingFailure), TimeSpan.Zero).AsTask();
        Ensure(!pending.IsCompleted && pendingFailure.DisposeCount == 0,
            "borrowed builder stays available until the provider operation actually finishes");
        completion.SetException(providerError);
        Ensure(ReferenceEquals(await CaptureExceptionAsync(pending), providerError) && pendingFailure.DisposeCount == 1,
            "an asynchronously failed provider no longer borrows the builder and cleanup occurs once");

        provider.ApplyDefaults = builder =>
        {
            builder.UseTransport(defaultsFailure);
            throw providerError;
        };
        fault = await CaptureExceptionAsync(client.AddClusterAsync("orders", _ => callbackCount++).AsTask());
        Ensure(ReferenceEquals(fault, providerError) && defaultsFailure.DisposeCount == 1 &&
               callbackCount == 1 && provider.AddCalls == 1,
            "a failure in defaults never calls user configuration or the writer and cleans owned resources");

        provider.ApplyDefaults = null;
        fault = await CaptureExceptionAsync(client.AddClusterAsync("orders", builder =>
        {
            builder.UseTransport(userFailure);
            throw providerError;
        }).AsTask());
        Ensure(ReferenceEquals(fault, providerError) && userFailure.DisposeCount == 1 && provider.AddCalls == 1,
            "a failure in user configuration never dispatches the writer and cleans owned resources");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacementPublicationRemainsCommittedWhileOldChildIsStillOwned(bool cancelAfterPublish)
    {
        SharpLinkClusterKey cluster = "retiring";
        var retired = new BlockingRetiredClient();
        var replacementTransport = new ControlledMutationTransportFactory();
        await using var client = new SharpLinkMultiClusterClient(
            new SharpLinkMultiClusterOptions(),
            new Dictionary<SharpLinkClusterKey, SharpLinkClusterSlot>
            {
                [cluster] = new(cluster, retired, AllowDynamicContracts: true)
            }.ToFrozenDictionary(),
            FrozenDictionary<Type, SharpLinkClusterRouteRegistration>.Empty,
            []);
        using var cancellation = new CancellationTokenSource();
        var configured = 0;
        try
        {
            var pending = client.ReplaceClusterAsync(cluster,
                builder =>
                {
                    configured++;
                    builder.DisableRequestTimeout().UseTransport(replacementTransport);
                },
                cancelAfterPublish ? RaceCoordinationTimeout : TimeSpan.Zero,
                cancellation.Token).AsTask();
            await WaitForConditionAsync(() => !ReferenceEquals(retired, GetChildClient(client, cluster)),
                "the replacement must publish before retired leases are released");

            if (cancelAfterPublish)
            {
                Ensure(!pending.IsCompleted, "blocked old cleanup must leave a caller wait to cancel");
                cancellation.Cancel();
                await EnsureThrows<OperationCanceledException>(async () => await pending);
            }
            else
            {
                var result = await pending.WaitAsync(RaceCoordinationTimeout);
                Ensure(result is { Succeeded: true, Published: true, ReferencesReleased: false, ForcedStop: true },
                    "publication and bounded retirement are independently reported");
            }

            Ensure(configured == 1 && !ReferenceEquals(retired, GetChildClient(client, cluster)) &&
                   replacementTransport.DisposeCount == 0,
                "the committed live child is not reclaimed on retirement timeout or caller cancellation");
            retired.ReleaseCalls();
            var shutdown = client.StopAsync().AsTask();
            await retired.StopStarted.Task.WaitAsync(RaceCoordinationTimeout);
            Ensure(!shutdown.IsCompleted && retired.StopCount == 1, "shutdown must still own one blocked retired cleanup");
            retired.ReleaseStop();
            await shutdown.WaitAsync(RaceCoordinationTimeout);
            Ensure(retired.StopCount == 1 && replacementTransport.DisposeCount == 1,
                "the old and new runtime are each reclaimed once by coordinator ownership");
        }
        finally
        {
            retired.ReleaseCalls();
            retired.ReleaseStop();
        }
    }

    private class RootOnlyClient : ISharpLinkMultiClusterClient
    {
        public SharpLinkClientLifecycleState LifecycleState => throw new NotSupportedException();
        public SharpLinkReadinessState Readiness => throw new NotSupportedException();
        public ValueTask StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask ConnectAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask WaitForReadyAsync(SharpLinkClusterKey cluster, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool TryGetClusterStatus(SharpLinkClusterKey cluster, out SharpLinkClusterStatusSnapshot status)
            => throw new NotSupportedException();
        public SharpLinkClusterState GetClusterRuntimeState(SharpLinkClusterKey cluster) => throw new NotSupportedException();
        public SharpLinkReadinessState GetClusterReadiness(SharpLinkClusterKey cluster) => throw new NotSupportedException();
        public ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(SharpLinkClusterKey cluster,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public SharpLinkAssemblyRegistrationResult RegisterAssembly(SharpLinkClusterKey cluster, Assembly assembly)
            => throw new NotSupportedException();
        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(SharpLinkClusterKey cluster,
            Assembly assembly, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(SharpLinkClusterKey cluster,
            Assembly oldAssembly, Assembly newAssembly, TimeSpan gracefulTimeout, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ExternalMutationClient : RootOnlyClient, ISharpLinkMultiClusterMutationControl
    {
        internal int DefaultsCalls { get; private set; }
        internal int AddCalls { get; private set; }
        internal bool AllowsDynamicContracts { get; private set; }
        internal Action<SharpLinkClientBuilder>? ApplyDefaults { get; set; }
        internal Func<ValueTask<SharpLinkClusterReplacementResult>>? Replace { get; set; }

        public void ConfigureChildBuilder(SharpLinkClientBuilder builder)
        {
            DefaultsCalls++;
            ApplyDefaults?.Invoke(builder);
        }

        public ValueTask<SharpLinkClusterAddResult> AddClusterAsync(
            SharpLinkClusterKey cluster, SharpLinkClientBuilder builder, bool allowDynamicContracts,
            CancellationToken cancellationToken)
        {
            AddCalls++;
            AllowsDynamicContracts = allowDynamicContracts;
            return ValueTask.FromResult(new SharpLinkClusterAddResult
            {
                FailureCode = SharpLinkClusterMutationFailureCode.Busy
            });
        }

        public ValueTask<SharpLinkClusterReplacementResult> ReplaceClusterAsync(SharpLinkClusterKey cluster,
            SharpLinkClientBuilder builder, TimeSpan gracefulTimeout, CancellationToken cancellationToken)
            => Replace!();

        public ValueTask<SharpLinkClusterRemovalResult> RemoveClusterAsync(
            SharpLinkClusterKey cluster, TimeSpan gracefulTimeout, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
