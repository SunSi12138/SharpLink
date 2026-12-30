using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    public async Task IncorrectHandwrittenPreparedFactsShouldRejectBeforeServerBuildSucceeds()
    {
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(INStudyFactsProbe).Assembly, out var manifest);
        Ensure(loaded.Succeeded, "the real generated manifest loads");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(INStudyFactsProbe));
        var count = new NStudyStubMetadataCounts { CorruptPreparedFacts = true };
        var source = new FixedGeneratedManifestSource([new NStudyCountingManifest(manifest, contract.ContractId, count)]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(source, provider)
            .ReplaceService<INStudyFactsProbe>(new NStudyFactsProbe()).UseTcp(0, IPAddress.Loopback);

        try
        {
            await using var unexpected = (SharpLinkServer)builder.Build();
            throw new InvalidOperationException("The server must not accept a Stub with mismatching invocation facts.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("needs exact generated method facts", StringComparison.Ordinal))
        {
            Ensure(count.PreparedCount > 0 && count.Executed.IsEmpty, "registration fails before any bad executor is used");
        }
    }

    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public async Task NStudyGeneratedFactsSurviveQueueDecodeAndOutputMappingWithoutStubMetadataReads(string transport)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var trace = new NStudyTrace(transport);
        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(INStudyFactsProbe).Assembly, out var manifest);
        Ensure(load.Succeeded, "the real generated fixture manifest loads");
        var aContract = manifest!.Contracts.Single(item => item.ContractType == typeof(INStudyFactsProbe));
        var aCid = aContract.ContractId;
        var bCid = manifest.Contracts.Single(item => item.ContractType == typeof(IShutdownCleanupProbe)).ContractId;
        var methodId = aContract.Methods.Single(item => item.Name == nameof(INStudyFactsProbe.MeasureAsync)).MethodId;
        var outputId = aContract.Methods.Single(item => item.Name == nameof(INStudyFactsProbe.ReadSamplesAsync)).MethodId;
        var count = new NStudyStubMetadataCounts();
        var wrap = new NStudyCountingManifest(manifest, aCid, count);
        var clientSource = new FixedGeneratedManifestSource([manifest]);
        var serverSource = new FixedGeneratedManifestSource([wrap]);
        var receiver = new NStudyCountingCompression();
        var sender = new NStudyCountingCompression();
        var probe = new NStudyFactsProbe();
        var recorder = new NStudyFactsInterceptor();
        var mapper = new NStudyFactsMapper();
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(serverSource, provider).ReplaceService<INStudyFactsProbe>(probe)
            .UseRuntime(options => options.Compression.Providers.Add(receiver))
            .AddInterceptor(recorder).UseExceptionMapper(mapper)
            .UseAdmissionControl(options =>
            {
                options.AddContract(aCid, rule => rule.UseConcurrency(1));
                options.MaxQueuedCalls = 1;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(15);
            });
        var memoryName = transport == "shared-memory" ? $"sharplink-n-facts-{Guid.NewGuid():N}" : null;
        if (memoryName is null)
            builder.UseTcp(0, IPAddress.Loopback);
        else
            builder.UseSharedMemory(memoryName);
        var port = memoryName is null ? ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port : 0;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = NewNStudyClient(clientSource, port, memoryName,
            settings => settings.UseRuntime(options => options.Compression.Providers.Add(sender)));
        var cold = count.PreparedCount;
        Ensure(cold == aContract.Methods.Count &&
               !RuntimeHelpers.IsReferenceOrContainsReferences<PreparedMethodFacts>(),
            "each registered method is prepared once; the queued facts and executor slot hold no object reference");
        try
        {
            await server.StartAsync(ct);
            await client.ConnectAsync(ct);
            var aProxy = client.CreateProxy<INStudyFactsProbe>();
            var bProxy = client.CreateProxy<IShutdownCleanupProbe>();
            await aProxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            await bProxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            var session = NStudyClientSession(client);
            var aBinding = session.CapturePreparedRoute(aCid).Acknowledgement;
            var bBinding = session.CapturePreparedRoute(bCid).Acknowledgement;
            var peer = NStudyServerConnection(server);
            Ensure(peer.VersionSessionIdentity == aBinding.Authority.PhysicalSession &&
                   peer.AuthenticationContext?.Subject == "n-validation" &&
                   (memoryName is null ? session.RemoteEndPoint is IPEndPoint : session.Input is SharedMemoryPipeReader),
                "real Session and generated contract are authenticated");
            trace.Record("GeneratedEntriesPreparedOnlyDuringRegistration", aBinding, bBinding);
            var a = aProxy.Service;
            var b = bProxy.Service;
            var holding = a.OccupyAsync(ct).AsTask();
            await probe.Started.WaitAsync(ct);
            var batch = Enumerable.Repeat((byte)17, 1024 * 1024 + 64).ToArray();
            var measure = a.MeasureAsync(batch, ct).AsTask();
            var kernel = server.CurrentAdmissionProgramForTests!.Kernel;
            await WaitForNStudyAsync(() => kernel.QueuedCalls == 1, ct);
            Ensure(receiver.Decoded == 0 && sender.Compressed > 0 && count.PreparedCount == cold &&
                   count.Invocations(methodId) == 0 && !recorder.Methods.ContainsKey(methodId) &&
                   await b.TouchAsync(1, ct) == 101,
                "actual compressed business goes to admission before provider decode and interception, with no Stub metadata access");
            trace.Record("QueuedCompressedHeadUsesPrecomputedFactsBeforeDecode", aBinding);

            probe.Release();
            Ensure(await holding.WaitAsync(ct) == 42 && await measure.WaitAsync(ct) == batch.Length + 17,
                "normal offloaded decode invokes the typed stub with unchanged business data");
            Ensure(server.DecodeStartedWorkCountForDiagnostics == 1 && receiver.Decoded == 1 &&
                   recorder.Methods.TryGetValue(methodId, out var measured) && measured.ContractId == aCid &&
                   measured.Kind == RpcMethodKind.Unary && measured.IsIdempotent && measured.HasMethodTimeout &&
                   measured.MethodTimeout == TimeSpan.FromSeconds(15) && measured.SupportsCancellation &&
                   measured == aContract.Methods.Single(item => item.MethodId == methodId).Invocation &&
                   count.PreparedCount == cold &&
                   count.Invocations(methodId) == 1,
                "one real persistent decode and the same generated method facts reach the server interceptor");
            trace.Record("PersistentWorkerAndInterceptorReuseExactMethodFacts", aBinding);

            Ensure(await a.UploadSamplesAsync(FactInput(), ct) == 23,
                "actual generated ClientStreaming consumes the expected typed values");
            var duplex = new List<int>();
            await foreach (var value in a.ExchangeSamplesAsync(FactInput(), ct).WithCancellation(ct))
                duplex.Add(value);
            Ensure(duplex.SequenceEqual([12, 13]), "actual generated Duplex preserves input order and returns both results");

            // The contract has one permit and no OneWay queue. Duplex EOF can
            // arrive before the permit returns, and OneWay completes locally.
            await WaitForNStudyAsync(() => kernel.ActivePermits == 0, ct);
            await a.NotifySampleAsync(5);
            await WaitForNStudyAsync(() => probe.NotifyValue == 5 && kernel.ActivePermits == 0, ct);
            await a.NotifySamplesAsync(FactInput());
            await WaitForNStudyAsync(() => probe.NotifyValue == 5 && probe.NotifyStreamTotal == 23 &&
                peer.PreparedBindings.Snapshot() == (2, 0, 0) && peer.Session.StreamManager.ActiveStreamCount == 0 &&
                kernel.ActivePermits == 0, ct);

            foreach (var (name, kind, inputs) in new[]
            {
                (nameof(INStudyFactsProbe.UploadSamplesAsync), RpcMethodKind.ClientStreaming, 1),
                (nameof(INStudyFactsProbe.ExchangeSamplesAsync), RpcMethodKind.DuplexStreaming, 1),
                (nameof(INStudyFactsProbe.NotifySampleAsync), RpcMethodKind.OneWay, 0),
                (nameof(INStudyFactsProbe.NotifySamplesAsync), RpcMethodKind.OneWay, 1)
            })
            {
                var entry = aContract.Methods.Single(item => item.Name == name);
                Ensure(recorder.Methods.TryGetValue(entry.MethodId, out var observed) &&
                       observed == entry.Invocation && observed.Kind == kind &&
                       observed.ClientStreamCount == inputs && observed.HasClientStreams == (inputs != 0) &&
                       recorder.Visits(entry.MethodId) == 1 && count.Invocations(entry.MethodId) == 1 &&
                       count.PreparedCount == cold,
                    $"the interceptor and generated executor use the same complete {kind} descriptor for {name}");
            }
            trace.Record("GeneratedUploadDuplexAndBothOneWayShapesUseTheirExactFacts", aBinding, bBinding);

            // Exercise ordinary application error mapping without interceptor
            // context. The original streaming call supplies its own method facts.
            server.TryReplaceInterceptors([]).RequirePublished();
            Ensure(await a.MeasureAsync([17, 18], ct) == 19 && count.Invocations(methodId) == 2 &&
                   count.PreparedCount == cold && recorder.Visits(methodId) == 1,
                "direct and intercepted calls reach the same prepared method without a legacy ID dispatch");
            trace.Record("DirectAndInterceptedCallsUseOnePreparedEntry", aBinding);
            await using var samples = a.ReadSamplesAsync(ct).GetAsyncEnumerator(ct);
            Ensure(await samples.MoveNextAsync().AsTask().WaitAsync(ct) && samples.Current == 7,
                "normal generated output arrives before the application's unavailable sample");
            try
            {
                await samples.MoveNextAsync().AsTask().WaitAsync(ct);
                throw new InvalidOperationException("Expected the service's normal business error.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
            {
                Ensure(error.Message == "Samples are unavailable.", "wire mapping preserves the configured business status");
            }
            await WaitForNStudyAsync(() => peer.PreparedBindings.Snapshot() == (2, 0, 0), ct);
            Ensure(mapper.Method is { } output && output.ContractId == aCid && output.MethodId == outputId &&
                   output.Kind == RpcMethodKind.ServerStreaming && output.SupportsCancellation &&
                   output == aContract.Methods.Single(item => item.MethodId == outputId).Invocation &&
                   count.PreparedCount == cold &&
                   count.Invocations(outputId) == 1 && !recorder.Methods.ContainsKey(outputId) &&
                   await b.TouchAsync(2, ct) == 102,
                "output mapper keeps the actual original descriptor with no interceptor and no Stub metadata re-read");
            trace.Record("OutputErrorMapsOriginalFactsWithoutInterceptorOrStubRead", aBinding, bBinding);
        }
        finally { probe.Release(); }
    }

    private static async IAsyncEnumerable<int> FactInput()
    {
        yield return 11;
        await Task.CompletedTask;
        yield return 12;
    }

    private sealed class NStudyFactsInterceptor : ISharpLinkInterceptor
    {
        internal ConcurrentDictionary<long, RpcMethodDescriptor> Methods { get; } = new();
        private readonly ConcurrentDictionary<long, int> _visits = new();
        internal int Visits(long method) => _visits.GetValueOrDefault(method);
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Methods[context.Method.MethodId] = context.Method;
            _visits.AddOrUpdate(context.Method.MethodId, 1, static (_, count) => count + 1);
            return next.InvokeAsync(request);
        }
    }

    private sealed class NStudyFactsMapper : IRpcExceptionMapper
    {
        internal RpcMethodDescriptor? Method { get; private set; }
        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Method = context.Method;
            return new(SharpLinkErrorCode.FailedPrecondition, "Samples are unavailable.", exception);
        }
    }

    private sealed class NStudyStubMetadataCounts
    {
        internal int Prepared;
        internal bool CorruptPreparedFacts;
        internal readonly ConcurrentDictionary<long, int> Executed = new();
        internal int Invocations(long method) => Executed.GetValueOrDefault(method);
        internal int PreparedCount => Volatile.Read(ref Prepared);
    }

    private sealed class NStudyCountingStub(IRpcStub inner, NStudyStubMetadataCounts count)
        : IRpcStub
    {
        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            Interlocked.Increment(ref count.Prepared);
            if (!inner.TryPrepareMethod(methodId, out method))
                return false;
            if (count.CorruptPreparedFacts)
                method = method with { Descriptor = method.Descriptor with { IsIdempotent = !method.Descriptor.IsIdempotent } };
            var execute = method.Execute;
            var declared = method.Descriptor;
            method = method with
            {
                Execute = (object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor facts,
                    long request, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output, CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline) =>
                {
                    Ensure(facts == declared, "the generated executor receives the original complete descriptor");
                    count.Executed.AddOrUpdate(methodId, 1, static (_, calls) => calls + 1);
                    return execute(service, bridge, in facts, request, arguments, output, cancellationToken, in entryDeadline);
                }
            };
            return true;
        }
    }

    private sealed class NStudyCountingManifest(
        ISharpLinkGeneratedAssemblyManifest original, long contract, NStudyStubMetadataCounts count)
        : ISharpLinkGeneratedAssemblyManifest
    {
        public int ApiVersion => original.ApiVersion;
        public int ProtocolVersion => original.ProtocolVersion;
        public string GeneratorVersion => original.GeneratorVersion;
        public Assembly OwnerAssembly => original.OwnerAssembly;
        public RpcHash128 RpcAssemblyHash => original.RpcAssemblyHash;
        public string CompileTimeDescriptor => original.CompileTimeDescriptor;
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; } = original.Contracts.Select(item =>
            item.ContractId == contract ? item with
            {
                StubFactory = codecs => new NStudyCountingStub(item.StubFactory(codecs), count)
            } : item).ToArray();
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => original.Services;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => original.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => original.ContractCodecs;
        public IReadOnlyList<string> Dependencies => original.Dependencies;
        public IReadOnlyList<string> ContractDependencies => original.ContractDependencies;
    }
}

[RpcContract]
public interface INStudyFactsProbe : IService
{
    ValueTask<int> OccupyAsync(CancellationToken cancellationToken);

    [Idempotent]
    [SharpLink.Sdk.Timeout(15)]
    ValueTask<int> MeasureAsync(byte[] batch, CancellationToken cancellationToken);

    IAsyncEnumerable<int> ReadSamplesAsync(CancellationToken cancellationToken);
    ValueTask<int> UploadSamplesAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken);
    IAsyncEnumerable<int> ExchangeSamplesAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken);

    [Oneway]
    [NonCancellable]
    ValueTask NotifySampleAsync(int value);

    [Oneway]
    [NonCancellable]
    ValueTask NotifySamplesAsync(IAsyncEnumerable<int> values);
}

[RpcService]
public sealed class NStudyFactsProbe : INStudyFactsProbe
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _notifyValue;
    private int _notifyStreamTotal;

    internal Task Started => _entered.Task;
    internal int NotifyValue => Volatile.Read(ref _notifyValue);
    internal int NotifyStreamTotal => Volatile.Read(ref _notifyStreamTotal);
    internal void Release() => _release.TrySetResult();

    public async ValueTask<int> OccupyAsync(CancellationToken cancellationToken)
    {
        _entered.TrySetResult();
        await _release.Task.WaitAsync(cancellationToken);
        return 42;
    }

    public ValueTask<int> MeasureAsync(byte[] batch, CancellationToken cancellationToken)
        => ValueTask.FromResult(batch.Length + batch[0]);

    public async ValueTask<int> UploadSamplesAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken)
    {
        var sum = 0;
        await foreach (var value in values.WithCancellation(cancellationToken))
            sum += value;
        return sum;
    }

    public async IAsyncEnumerable<int> ExchangeSamplesAsync(IAsyncEnumerable<int> values,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var value in values.WithCancellation(cancellationToken))
            yield return value + 1;
    }

    public ValueTask NotifySampleAsync(int value)
    {
        Volatile.Write(ref _notifyValue, value);
        return ValueTask.CompletedTask;
    }

    public async ValueTask NotifySamplesAsync(IAsyncEnumerable<int> values)
        => Volatile.Write(ref _notifyStreamTotal, await UploadSamplesAsync(values, CancellationToken.None));

    public async IAsyncEnumerable<int> ReadSamplesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return 7;
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Sample store is unavailable.");
    }
}
