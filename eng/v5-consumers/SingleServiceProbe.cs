using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Sdk;

namespace SharpLink;

[RpcContract]
public interface ISingleEcho : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken token);
}

[RpcService]
public sealed class SingleEcho : ISingleEcho
{
    public int Calls;
    public ValueTask<int> EchoAsync(int value, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(value + 1);
    }
}

internal static class SingleServiceProbe
{
    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var pipe = "sl-single-" + Guid.NewGuid().ToString("N");
        var expose = Expose.On("in");
        var instance = new SingleEcho();
        var owner = typeof(ISingleEcho).Assembly;
        var generated = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Single(m => m.OwnerAssembly == owner);
        var observed = new ObservedManifest(generated);

        // An available assembly and global bootstrap entry cannot repair an empty frozen snapshot.
        await using (var empty = SharpLinkNode.CreateBuilder().UseGeneratedManifests([])
            .ListenPipe("in", pipe).AllowAnonymous("in").Build())
        {
            var missing = await empty.TryCreateServiceAsync<ISingleEcho>(instance, expose, ct);
            if (missing.Code != RpcChangeCode.NotFound)
                throw new InvalidDataException("A single registration bypassed its manifest snapshot.");
        }

        await using var host = SharpLinkNode.CreateBuilder().UseGeneratedManifests([observed])
            .ListenPipe("in", pipe).AllowAnonymous("in").Build();
        // Build validates the entire supplied manifest. Measure only registration through retirement.
        var before = observed.GroupReads;
        await using (var registration = await host.CreateServiceAsync<ISingleEcho>(instance, expose, ct))
        {
            await host.StartAsync(ct);
            await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
            await client.StartAsync(ct);
            await using var session = await client.OpenSessionAsync("out", ct);
            if (await session.GetProxy<ISingleEcho>().EchoAsync(41, ct) != 42)
                throw new InvalidDataException("Incorrect static service response.");
        }
        var reads = observed.GroupReads - before;
        var prepared = observed.Prepared;
        var executed = observed.Executed;
        if (reads != 0 || prepared != 1 || executed != 1 || instance.Calls != 1)
            throw new InvalidDataException($"Group reads={reads}, prepared={prepared}, executed={executed}, calls={instance.Calls}.");

        // Exercise the real assembly path as a positive control for the observer on JIT.
        var group = await host.TryCreateServiceAsync(owner, expose, ct);
        var controlReads = observed.GroupReads - before;
        if (RuntimeFeature.IsDynamicCodeSupported
            ? !group.Succeeded || controlReads <= 0
            : group.Code != RpcChangeCode.PlatformNotSupported || controlReads != 0)
            throw new InvalidDataException($"Unexpected assembly registration: {group.Code}, reads={controlReads}.");
        if (group.Value is { } handle) await handle.DisposeAsync();
        Console.WriteLine(FormattableString.Invariant(
            $"{reads} {prepared} {executed} {instance.Calls} {controlReads} {group.Code?.ToString() ?? "Created"}"));
    }

    private sealed class ObservedManifest : ISharpLinkGeneratedAssemblyManifest, ISharpLinkReferencedCodecDependencyManifest
    {
        private readonly ISharpLinkGeneratedAssemblyManifest _inner;
        internal int GroupReads, Prepared, Executed;

        internal ObservedManifest(ISharpLinkGeneratedAssemblyManifest inner)
        {
            _inner = inner;
            Contracts = inner.Contracts.Select(c => c.ContractType == typeof(ISingleEcho)
                ? c with { StubFactory = codecs => new ObservedStub(c.StubFactory(codecs), this) }
                : c).ToArray();
        }

        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; }
        public Assembly OwnerAssembly => _inner.OwnerAssembly;
        public int ApiVersion => _inner.ApiVersion;
        public int ProtocolVersion => _inner.ProtocolVersion;
        public string GeneratorVersion => _inner.GeneratorVersion;
        public RpcHash128 RpcAssemblyHash => _inner.RpcAssemblyHash;
        public string CompileTimeDescriptor => _inner.CompileTimeDescriptor;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => _inner.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => _inner.ContractCodecs;
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => Observe(_inner.Services);
        public IReadOnlyList<string> Dependencies => Observe(_inner.Dependencies);
        public IReadOnlyList<string> ContractDependencies => Observe(_inner.ContractDependencies);
        // The bound codec provider may consult this table even for an int. It is not an assembly lookup.
        public IReadOnlyList<SharpLinkReferencedCodecDependency> ReferencedCodecDependencies =>
            ((ISharpLinkReferencedCodecDependencyManifest)_inner).ReferencedCodecDependencies;

        private T Observe<T>(T value)
        {
            Interlocked.Increment(ref GroupReads);
            return value;
        }
    }

    private sealed class ObservedStub(IRpcStub inner, ObservedManifest observer) : IRpcStub
    {
        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            if (!inner.TryPrepareMethod(methodId, out method)) return false;
            Interlocked.Increment(ref observer.Prepared);
            var execute = method.Execute;
            method = method with { Execute = Invoke };
            return true;

            ValueTask Invoke(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor descriptor,
                long id, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output, CancellationToken token,
                in RpcGeneratedEntryDeadline deadline)
            {
                Interlocked.Increment(ref observer.Executed);
                return execute(service, bridge, descriptor, id, arguments, output, token, deadline);
            }
        }
    }
}
