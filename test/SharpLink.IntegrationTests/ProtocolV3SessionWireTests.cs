using System.Reflection;

namespace SharpLink.IntegrationTests;

// Reuse the existing TCP recording adapter to inspect bytes emitted by the
// production client and server, including the optimized generated call site.
public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [NotInParallel]
    public async Task HandshakeGrantCarriesTheFirstGeneratedRequestWithoutAnExtraBind()
    {
        var listener = new RecordingListener();
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create().UseTransport(listener).Build();
        var dialer = new RecordingDialer(listener.LocalEndPoint!);
        await using var client = SharpLinkClientBuilder.Create().UseTransport(dialer)
            .RequireContract<ITestService>().DisableRequestTimeout().Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);

        var connections = (ClientConnection[])typeof(SharpLinkClient).GetField("_readyConnections",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var session = connections.Single().Session;
        var operations = session.ContractBindOperationForDiagnostics;
        var afterConnect = dialer.Snapshot().Length;
        var service = client.GetProxy<ITestService>();
        Require(await service.AddAsync(17, 25).AsTask().WaitAsync(timeout.Token) == 42,
            "generated call should succeed before explicit preparation");
        Require(operations == session.ContractBindOperationForDiagnostics,
            "the initial call must not trigger a cold bind");

        var outbound = dialer.Snapshot();
        var inbound = listener.Snapshot();
        Require(outbound[0] == 0x8A && outbound[1] == (byte)ProtocolV2FrameType.HandshakeRequest &&
                inbound[0] == 0x8A && inbound[1] == (byte)ProtocolV2FrameType.HandshakeResponse,
            "both sides of the active connection must start with a v3 handshake");
        var frames = new ReadOnlySequence<byte>(outbound.AsMemory(afterConnect));
        var requests = 0;
        while (ProtocolV3FrameParser.TryReadFrame(ref frames, session.RuntimeContext.Protocol,
                   out var header, out var payload))
        {
            Require(header.Type != ContractBindingWire.Bind, "no Bind control after Connect");
            if (header.Type != ProtocolV2FrameType.Request)
                continue;
            requests++;
            Require(header.Priority == RpcFramePriority.Request && (header.RequestId & 1) == 1,
                "dialer requests must use the request lane and odd IDs");
            Require(payload.Length == 16 && ProtocolV3Constants.HeaderBytes == 16,
                "exactly one 8-byte route followed by two Int32 arguments");
            Require(ProtocolV3FrameParser.TryReadRouteId(ref payload, out var id), "valid method route");
            Require(BinaryPrimitives.ReadInt32LittleEndian(payload.FirstSpan) == 17 &&
                    BinaryPrimitives.ReadInt32LittleEndian(payload.FirstSpan[4..]) == 25,
                "the body starts immediately after the route");

            var table = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single().PreparedBindings;
            var dispatch = table.BorrowDispatch(id, out var use);
            using (use)
            {
                Require(dispatch.HasMethod && dispatch.IsBound && dispatch.Facts.Descriptor.Kind == RpcMethodKind.Unary,
                    "captured request resolves to the bound unary method");
                var method = dispatch.Facts.Descriptor;
                var receipt = session.CapturePreparedRoute(method.ContractId);
                Require(receipt.FromHandshake && receipt.GetRouteId(method.MethodId) == id,
                    "the client selected the exact method route returned in the handshake");
                Require(table.TryResolve(receipt.Token, out var registration),
                    "the server must still own this exact registration");
                VerifyRetiredRouteCannotEnterReplacement(table, registration, method.MethodId);
            }
        }
        Require(requests == 1 && frames.IsEmpty, "one complete generated request");
    }

    private static void VerifyRetiredRouteCannotEnterReplacement(ServerPreparedBindings table,
        ServiceRegistration registration, long methodId)
    {
        var selected = new HashSet<long> { methodId };
        Require(table.TryInstall(registration, out var oldToken, out var oldMethods, selected),
            "install an independent grant for one method of the service");
        Require(oldMethods.Length == 1 && oldMethods[0].MethodId == methodId,
            "a partial declaration must allocate only the requested route");
        var old = oldMethods[0].RouteId;
        Require(table.BorrowDispatch(old, out var pin).HasMethod, "enter old dispatch");
        using (pin)
        {
            table.Release(oldToken);
            Require(!pin.CanPrepareDispatch(), "retirement must close new admission");
            Require(table.TryInstall(registration, out var replacement, out var newMethods), "install replacement");
            try
            {
                var current = newMethods.Single(m => m.RouteId.SlotIndex == old.SlotIndex);
                Require(current.RouteId.Generation > old.Generation, "reused slot must advance generation");
                Require(!table.BorrowDispatch(old, out var stale).IsBound, "reject the old generation");
                stale.Dispose();
                var next = table.BorrowDispatch(current.RouteId, out var active);
                using (active)
                    Require(next.HasMethod && next.Facts.Descriptor.MethodId == current.MethodId,
                        "new generation must resolve to its own method");
            }
            finally
            {
                table.Release(replacement);
            }
        }
    }

    private sealed class RecordingDialer(EndPoint endpoint) : IClientTransportFactory
    {
        private readonly SocketClientTransportFactory _inner = new(endpoint);
        private RecordingWriter? _writer;

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var connection = await _inner.ConnectAsync(cancellationToken);
            var writer = new RecordingWriter(connection.Output);
            Volatile.Write(ref _writer, writer);
            return new RecordingConnection(connection, writer);
        }

        internal byte[] Snapshot() => Volatile.Read(ref _writer)!.Snapshot();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
