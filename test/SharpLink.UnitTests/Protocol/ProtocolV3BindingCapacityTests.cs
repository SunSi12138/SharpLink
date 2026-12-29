using System.Linq;
using System.Net;
using System.Reflection;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.UnitTests.Protocol;

public sealed partial class ProtocolV3BindingCapacityTests
{
    [Test]
    public void BindingLimitsAreValidatedAndCopiedIndependently()
    {
        var runtime = new SharpLinkRuntimeOptions();
        var options = runtime.Protocol;
        Ensure(options.KnownPeerHandshakeFramePayloadBytes == 1024 &&
            options.MaxMethodRoutesPerConnection == 65_536, "conservative defaults");
        options.KnownPeerHandshakeFramePayloadBytes = SharpLinkProtocolOptions.MaxMaxFramePayloadBytes;
        options.MaxMethodRoutesPerConnection = (int)RpcRouteId.MaxSlotIndex;
        var snapshot = runtime.CloneValidated().Protocol;
        options.MaxMethodRoutesPerConnection++;
        ExpectInvalid(options, nameof(options.MaxMethodRoutesPerConnection));
        options.MaxMethodRoutesPerConnection = 0;
        ExpectInvalid(options, nameof(options.MaxMethodRoutesPerConnection));
        options.MaxMethodRoutesPerConnection = 1;
        options.KnownPeerHandshakeFramePayloadBytes++;
        ExpectInvalid(options, nameof(options.KnownPeerHandshakeFramePayloadBytes));
        options.KnownPeerHandshakeFramePayloadBytes = 1023;
        ExpectInvalid(options, nameof(options.KnownPeerHandshakeFramePayloadBytes));
        Ensure(snapshot.MaxMethodRoutesPerConnection == RpcRouteId.MaxSlotIndex &&
            snapshot.KnownPeerHandshakeFramePayloadBytes == SharpLinkProtocolOptions.MaxMaxFramePayloadBytes &&
            snapshot.MaxFramePayloadBytes == SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes,
            "the validated runtime snapshot preserves both settings without changing the frame limit");
    }

    private static void ExpectInvalid(SharpLinkProtocolOptions options, string name)
    {
        try { options.Validate(); }
        catch (ArgumentOutOfRangeException error) when (error.ParamName == name) { return; }
        throw new InvalidOperationException($"Invalid {name} was accepted.");
    }

    [Test]
    [Arguments(8, 1024, 4194304, 1)]
    [Arguments(8, 4194304, 1024, 1)]
    [Arguments(8, 1144, 4194304, 1)]
    [Arguments(8, 1145, 4194304, 0)]
    [Arguments(8, 4194304, 4194304, 0)]
    [Arguments(256, 4194304, 4194304, 0)]
    [Arguments(257, 4194304, 4194304, 1)]
    public Task TcpHandshakeFitsBothDirectionsBeforePublishingReady(
        int count, int knownPeerLimit, int clientLimit, int expectedBinds)
        => VerifyHandshakeAsync(count, knownPeerLimit, clientLimit, expectedBinds, 65_536);

    [Test]
    public Task TcpHandshakeHonorsConfiguredSessionCapacity()
        => VerifyHandshakeAsync(8, 4194304, 4194304, expectedBinds: 0, sessionCapacity: 7);

    private static async Task VerifyHandshakeAsync(int count, int knownPeerLimit, int clientLimit,
        int expectedBinds, int sessionCapacity)
    {
        // Response budget for eight single-method receipts: 23 fixed + 64 reserved
        // for compression + 2 count + 8 * (116 + 16) = 1145 bytes.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var manifest = new BindingManifest(count);
        var source = new FixedGeneratedManifestSource([manifest]);
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source)
            .UseProtocol(options =>
            {
                options.MaxFramePayloadBytes = knownPeerLimit;
                options.MaxMethodRoutesPerConnection = sessionCapacity;
            })
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(timeout.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseGeneratedManifestSource(source).UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseProtocol(options =>
            {
                options.MaxFramePayloadBytes = clientLimit;
                options.KnownPeerHandshakeFramePayloadBytes = knownPeerLimit;
            }).Build();
        await client.ConnectAsync(timeout.Token);

        var session = ReadySession(client);
        Ensure(session.NegotiatedMaxFramePayloadBytes == Math.Min(knownPeerLimit, clientLimit) &&
            session.ContractBindOperationForDiagnostics == (ulong)expectedBinds &&
            session.PreparedBindingCount == Math.Min(count, sessionCapacity), "only overflow uses post-handshake Bind");
        var slots = new HashSet<uint>();
        foreach (var contract in manifest.Contracts)
        {
            var captured = session.TryCaptureHandshakeRoute(contract.ContractId, manifest.RpcAssemblyHash, out var route);
            Ensure(captured == (contract.ContractId <= sessionCapacity), "each fitting declaration has its own grant");
            if (!captured)
                continue;
            var id = route.GetRouteId(contract.Methods[0].MethodId);
            Ensure(id.IsValid && slots.Add(id.SlotIndex), "each method owns a distinct live slot");
        }
    }

    private static RpcSession ReadySession(SharpLinkClient client)
    {
        var ready = (ClientConnection[])typeof(SharpLinkClient)
            .GetField("_readyConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Ensure(ready.Length == 1, "one physical session ready");
        return ready[0].Session;
    }

    [Test]
    [Arguments(1, 1)]
    [Arguments(57, 65_536)]
    public async Task ColdBindFullPreservesTheOriginalGrantAndReportsCapacityLimits(
        int requestedMethods, int routeLimit)
    {
        // With one slot occupied, either the route quota is exhausted or the
        // second receipt alone is 116 + 57 * 16 = 1028 bytes on a 1024-byte peer.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var source = new FixedGeneratedManifestSource([new BindingManifest(2, requestedMethods)]);
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source)
            .UseProtocol(options =>
            {
                options.MaxFramePayloadBytes = 1024;
                options.MaxMethodRoutesPerConnection = routeLimit;
            }).UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(timeout.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .UseRequestTimeout().UseTcp("127.0.0.1", port).RequireContract<IProbe<int, byte>>().Build();
        await client.ConnectAsync(timeout.Token);
        var session = ReadySession(client);
        var original = session.CapturePreparedRoute(2);
        var channel = client.CreateContractChannel(client.GetLocalContract<IProbe<int, int>>());
        try
        {
            await channel.PrepareAsync(TimeSpan.FromSeconds(5), timeout.Token);
            throw new InvalidOperationException("The server must reject an oversized grant.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
        {
            Ensure(error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity &&
                !error.Message.Contains("slots are occupied", StringComparison.Ordinal),
                "the wire status cannot establish that the binding slots are full");
            if (requestedMethods == 57)
                Ensure(error.Message.Contains("1028 bytes", StringComparison.Ordinal) &&
                    error.Message.Contains("1024 bytes", StringComparison.Ordinal),
                    "the client can prove that this receipt exceeds the negotiated frame");
            else
                Ensure(error.Message.Contains("method route capacity", StringComparison.Ordinal) &&
                    error.Message.Contains("binding slots", StringComparison.Ordinal) &&
                    error.Message.Contains("BindAck frame", StringComparison.Ordinal),
                    "a route quota failure names all possible limits");
        }
        Ensure(session.ContractBindOperationForDiagnostics == 1 && session.PreparedBindingCount == 1 &&
            ReferenceEquals(original, session.CapturePreparedRoute(2)) && original.IsOpenOn(session),
            "one real cold Bind failed without changing the first grant");
    }

    [Test]
    [Arguments(1527, 32768, 65536, 1, 1, true)]
    [Arguments(1528, 32768, 65536, 1, 1, false)]
    [Arguments(1528, 32772, 65536, 1, 1, true)]
    [Arguments(1532, 65536, 32768, 1, 1, true)]
    [Arguments(1533, 65536, 32768, 1, 0, false)]
    [Arguments(1533, 1, 1, 1, 1, true)]
    [Arguments(2048, 32768, 32768, 2049, 0, true)]
    public async Task OverflowBindRespectsEachSendLaneWithoutRetiringThePeer(
        int width, int serverQueue, int clientQueue, int handshakeLimit, int expectedOperations, bool granted)
    {
        // A 32 KiB queue has 24,576 ordinary bytes including the 16-byte frame header.
        // BindAck costs 116 + 16*N payload bytes, while signed Bind costs 48 + 16*N.
        // Small queues admit one oversized frame. The handshake uses the control lane.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var manifest = new BindingManifest(2, width);
        var source = new FixedGeneratedManifestSource([manifest]);
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source)
            .UseRuntime(options =>
            {
                options.FlowControl.MaxSendQueueBytes = serverQueue;
                options.Protocol.MaxHandshakeBindEntries = handshakeLimit;
            }).UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .UseRequestTimeout().UseTcp("127.0.0.1", port).UseRuntime(options =>
            {
                options.FlowControl.MaxSendQueueBytes = clientQueue;
                options.Protocol.MaxHandshakeBindEntries = handshakeLimit;
                options.Protocol.KnownPeerHandshakeFramePayloadBytes = 64 * 1024;
            }).RequireContract<IProbe<int, byte>>().RegisterContract<IProbe<int, int>>().Build();
        await client.ConnectAsync(ct);
        var session = ReadySession(client);
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var peers = registry.SnapshotActive();
        Ensure(peers.Length == 1, "one server session");
        var grants = peers[0].PreparedBindings;
        var count = granted ? 2 : 1;
        Ensure(session.ContractBindOperationForDiagnostics == (ulong)expectedOperations &&
            session.PreparedBindingCount == count && grants.Snapshot() == (count, 0, 0),
            "only transmitted Binds consume an operation and only deliverable receipts own grants");
        Ensure(session.TryCaptureHandshakeRoute(1, manifest.RpcAssemblyHash, out var wide) == granted &&
            (!granted || wide.Acknowledgement.Routes?.Length == width), "the optional grant is complete or absent");

        var original = session.CapturePreparedBinding(2);
        var request = new ContractBind(1, manifest.RpcAssemblyHash, default);
        if (!granted && expectedOperations == 0)
        {
            // A direct signature-based Bind must also stop before allocating an
            // operation. A short fingerprint-only request can still succeed.
            var methods = new HandshakeMethod[width];
            for (var j = 0; j < width; j++)
                methods[j] = new(j + 1, (ulong)j + 1);
            try
            {
                await session.PrepareContractBindingAsync(request with { Methods = methods }, ct);
                throw new InvalidOperationException("An impossible signature list was sent.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity)
            {
            }
            Ensure(session.ContractBindOperationForDiagnostics == 0, "local rejection consumes no operation");
            var exact = await session.PrepareContractBindingAsync(request, ct);
            Ensure(exact.Status == ContractBindStatus.Bound && exact.Routes?.Length == width,
                "the response fits the remote queue even though a signed request would not fit locally");
        }
        else if (!granted)
        {
            var rejected = await session.PrepareContractBindingAsync(request, ct);
            Ensure(rejected.Status == ContractBindStatus.Full && rejected.BindingId == 0 &&
                grants.Snapshot() == (1, 0, 0), "server rejects an impossible receipt before granting routes");
        }

        Ensure(session.CapturePreparedBinding(2) == original, "the existing grant is untouched");
        var retry = await session.PrepareContractBindingAsync(new(2, manifest.RpcAssemblyHash, default), ct);
        Ensure(retry.Status == ContractBindStatus.Bound && retry.BindingId != original &&
            ReferenceEquals(ReadySession(client), session), "a subsequent Bind uses the same healthy session");
    }

    [Test]
    [Arguments(1532, true)]
    [Arguments(1533, false)]
    public async Task SchemaUpgradeChecksTheExpandedSignaturesBeforeTakingTheBindSlot(int width, bool fits)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var manifest = new BindingManifest(1, width);
        var source = new FixedGeneratedManifestSource([manifest]);
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source)
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 65536)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .DisableImplicitContractBinding().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 32768).Build();
        await client.ConnectAsync(ct);
        var session = ReadySession(client);
        var declarations = manifest.Contracts[0].Methods.Select(method =>
            new HandshakeMethod(method.MethodId, method.SignatureHash)).ToArray();
        var old = new ContractBind(1, new RpcHash128(2, 1), default) { Methods = [declarations[0]] };
        var receipt = await session.PrepareContractBindingAsync(old, ct, schema: true, schemaMethods: old.Methods);
        Ensure(receipt.Status == ContractBindStatus.Bound && receipt.Routes?.Length == 1,
            "the server approved the original single-method projection");
        var subset = session.CapturePreparedRoute(1, schema: true);
        // Model the verified owner recorded at takeover on this real TCP grant.
        // A fresh schema request starts short and expands under the binding gate.
        subset.CanaryOwner = manifest.RpcAssemblyHash;
        var operations = session.ContractBindOperationForDiagnostics;
        var request = new ContractBind(1, manifest.RpcAssemblyHash, default);
        try
        {
            var upgraded = await session.PrepareContractBindingAsync(request, ct, schema: true,
                schemaMethods: declarations);
            Ensure(fits && upgraded.Status == ContractBindStatus.Bound && upgraded.Target == receipt.Target &&
                upgraded.Routes?.Length == width && !subset.IsOpenOn(session) &&
                session.ContractBindOperationForDiagnostics == operations + 1, "the exact-fit upgrade was sent");
        }
        catch (SharpLinkException error) when (!fits && error.Code == SharpLinkErrorCode.ResourceExhausted &&
            error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity)
        {
            Ensure(session.ContractBindOperationForDiagnostics == operations && subset.IsOpenOn(session) &&
                ReferenceEquals(session.CapturePreparedRoute(1, schema: true), subset),
                "reject the expanded vector locally without changing the approved subset");
            var retry = await session.PrepareContractBindingAsync(request, ct);
            Ensure(retry.Status == ContractBindStatus.Bound && retry.Routes?.Length == width,
                "a short exact request can still use the ordinary send lane");
        }
        Ensure(ReferenceEquals(ReadySession(client), session), "rediscovery preserves the physical session");
    }

    [Test]
    [Arguments(1528, 32768, 65536)]
    [Arguments(1533, 65536, 32768)]
    public async Task RequiredOverflowBindReportsFullBeforeReadiness(int width, int serverQueue, int clientQueue)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var source = new FixedGeneratedManifestSource([new BindingManifest(1, width)]);
        var builder = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source)
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = serverQueue)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = clientQueue)
            .RequireContract<IProbe<int, int>>().Build();
        try
        {
            await client.ConnectAsync(guard.Token);
            throw new InvalidOperationException("A required Bind that cannot fit became ready.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
        {
            Ensure(client.ReadyConnectionCount == 0 && error.Message.Contains("Full", StringComparison.Ordinal),
                "both peers report a required declaration failure before publishing readiness");
        }
    }

    [Test]
    [Arguments(65_536)]
    [Arguments(65_537)]
    [Arguments(16_777_215)]
    public async Task SessionCapacitySpansReceiptsAndRetiredHighSlotsDoNotAlias(int capacity)
    {
        // Reuse one prepared executor set for the first 256 receipts. This exercises
        // 65,536 real active routes without duplicating the local contract metadata.
        var manifest = new BindingManifest(2, firstContractWidth: 256);
        await using var wide = manifest.Register(0);
        await using var single = manifest.Register(1);
        var table = capacity == 65_536 ? new ServerPreparedBindings() : new ServerPreparedBindings(capacity);
        var grants = new long[256];
        for (var i = 0; i < grants.Length; i++)
            Ensure(table.TryInstall(wide, out grants[i]), "fill the original capacity");
        var installed = table.TryInstall(single, out var grant, out var receipt);
        if (capacity == 65_536)
        {
            Ensure(!installed && grant == 0 && receipt.Length == 0, "the default capacity is unchanged");
            table.Release(grants[^1]);
            Ensure(table.TryInstall(single, out grant), "reclaim capacity after a rejected grant");
            table.Release(grant);
        }
        else
        {
            Ensure(installed && receipt.Length == 1, "a second contract exceeds the single-receipt ceiling");
            var old = receipt[0].RouteId;
            Ensure(old.SlotIndex == 65_537 && !table.IsRetired(old), "first slot beyond 16 bits");
            if (capacity == 65_537)
                Ensure(!table.TryInstall(single, out _), "the configured capacity is exact");
            var borrowed = table.BorrowDispatch(old, out var use);
            using (use)
            {
                Ensure(borrowed.HasMethod && borrowed.Facts.Descriptor.ContractId == 2, "dispatch the high route");
                table.Release(grant);
                Ensure(!use.CanPrepareDispatch() && table.IsRetired(old), "retirement closes borrowed admission");
                Ensure(table.TryInstall(single, out var nextGrant, out var next), "reuse the high slot");
                var fresh = next[0].RouteId;
                Ensure(fresh.SlotIndex == old.SlotIndex && fresh.Generation > old.Generation &&
                    !table.IsRetired(fresh) && table.IsRetired(old) && !table.BorrowDispatch(old, out _).IsBound,
                    "the retired generation cannot dispatch through the replacement");
                var replacement = table.BorrowDispatch(fresh, out var nextUse);
                using (nextUse)
                    Ensure(replacement.HasMethod && nextUse.CanPrepareDispatch(), "the new generation is admitted");
                table.Release(nextGrant);
                Ensure(table.IsRetired(old) && table.IsRetired(fresh), "the watermark advances across generations");
            }
        }
        foreach (var token in grants)
            table.Release(token);
        Ensure(table.Snapshot() == (0, 0, 0), "all grants and physical borrowers returned");
        table.Close();
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    // Closed types give the normal registration pipeline independent contract identities
    // without generating hundreds of source files. Both peers use the same checked manifest.
    private interface IProbe<T, U> : IService { }
    private sealed class Probe<T, U> : IProbe<T, U> { }

    private sealed class BindingManifest : ISharpLinkGeneratedAssemblyManifest
    {
        internal BindingManifest(int count, int firstContractWidth = 1)
        {
            Type[] types = [typeof(int), typeof(byte), typeof(short), typeof(long), typeof(ushort),
                typeof(uint), typeof(ulong), typeof(sbyte), typeof(string), typeof(bool), typeof(char),
                typeof(float), typeof(double), typeof(decimal), typeof(DateTime), typeof(Guid), typeof(TimeSpan)];
            var contracts = new SharpLinkGeneratedContractDescriptor[count];
            var services = new SharpLinkGeneratedServiceDescriptor[count];
            for (var index = 0; index < count; index++)
            {
                var first = types[index / types.Length];
                var second = types[index % types.Length];
                var contract = typeof(IProbe<,>).MakeGenericType(first, second);
                var service = typeof(Probe<,>).MakeGenericType(first, second);
                var id = index + 1;
                var fingerprint = id.ToString("x64");
                var methods = new SharpLinkGeneratedMethodDescriptor[index == 0 ? firstContractWidth : 1];
                for (var j = 0; j < methods.Length; j++)
                {
                    var method = new RpcMethodDescriptor(id, j + 1, RpcMethodKind.Unary, true, false, false, null);
                    methods[j] = new($"Invoke{j}", "test", "test", fingerprint, method) { SignatureHash = (ulong)j + 1 };
                }
                contracts[index] = new(contract, contract.FullName!, id, fingerprint, methods,
                    static (_, _) => throw new NotSupportedException(), _ => new Stub(methods));
                services[index] = new(contract, service, contract.FullName!, service.FullName!, id, fingerprint,
                    SharpLinkServiceLifetime.Singleton, [], _ => Activator.CreateInstance(service)!);
            }
            Contracts = contracts;
            Services = services;
        }

        internal ServiceRegistration Register(int index)
        {
            var contract = Contracts[index];
            var registration = ServiceRegistration.CreateSingleton(contract.ContractType,
                new Stub(contract.Methods), Activator.CreateInstance(Services[index].ImplementationType)!, ownsService: false);
            registration.PrepareContractMethods(this, contract);
            return registration;
        }

        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "binding-capacity-test";
        public Assembly OwnerAssembly => typeof(BindingManifest).Assembly;
        public RpcHash128 RpcAssemblyHash => new(1, (ulong)Contracts.Count);
        public string CompileTimeDescriptor => "binding-capacity-test";
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; }
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services { get; }
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
    }

    private sealed class Stub(IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods) : IRpcStub
    {
        public long InterfaceHash => methods[0].Invocation.ContractId;

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            if (methodId <= 0 || methodId > methods.Count)
            {
                method = default;
                return false;
            }
            method = new(methods[(int)methodId - 1].Invocation, Execute);
            return true;
        }

        private static ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output, CancellationToken cancellationToken,
            in RpcGeneratedEntryDeadline entryDeadline) => ValueTask.CompletedTask;
    }
}
