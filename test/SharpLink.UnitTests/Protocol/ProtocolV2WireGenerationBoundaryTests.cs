using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

public class ProtocolV2WireGenerationBoundaryTests
{
    [Test]
    public void NewerMinorOfferShouldNegotiateDownAndClientShouldRejectUnadvertisedMinor()
    {
        var policy = ProtocolV2NegotiationPolicy.Create(
            ProtocolV3Constants.MinorVersion,
            ProtocolV2Negotiator.AlwaysImplementedCapabilities,
            SharpLinkProtocolOptions.MinMaxFramePayloadBytes,
            1024,
            2048,
            Array.Empty<SharpLinkCompressionProviderBinding>());
        var offer = ProtocolV2Negotiator.CreateClientOffer(
            policy,
            ProtocolV2Capabilities.None,
            ReadOnlyMemory<byte>.Empty);
        var newer = checked((ushort)(ProtocolV3Constants.MinorVersion + 1));
        var negotiated = ProtocolV2Negotiator.NegotiateServer(offer with { MinorVersion = newer }, policy);
        Ensure(negotiated.Response.MinorVersion == ProtocolV3Constants.MinorVersion,
            "a higher offer must negotiate down to the supported v3 minor");
        var clientFailure = Capture(() => ProtocolV2Negotiator.ValidateServerResponse(
            offer,
            negotiated.Response with { MinorVersion = newer },
            policy));
        Ensure(clientFailure.Code == SharpLinkErrorCode.Unimplemented,
            "the client must reject an unadvertised minor");
    }

    [Test]
    public void ProtocolV3FeaturesShouldRoundTrip()
    {
        VerifyProtocolV3FramingHandshakeAutoBindAndCanary();
        VerifySymmetricPeerRpcChaosAndIsolationAsync().GetAwaiter().GetResult();
        VerifySchemaIntrospectionTranscodingAndJsonRpcAsync().GetAwaiter().GetResult();
    }

    private static void VerifyProtocolV3FramingHandshakeAutoBindAndCanary()
    {
        var limits = new SharpLinkProtocolOptions();
        var writer = new ArrayBufferWriter<byte>();
        var routeId = RpcRouteId.Pack(slotIndex: 7, generation: 42);

        // 1. 16-byte aligned Protocol v3 Request frame + 8-byte RpcRouteId prefix + optional metadata.
        var reqMeta = new SharpLinkMetadata(new KeyValuePair<string, string>("trace-id", "abc-123"));
        ProtocolV3FrameWriter.WriteRequestFrame(
            writer,
            requestId: 99,
            routeId: routeId,
            body: "hello"u8,
            flags: ProtocolV2FrameFlags.HasReturn,
            priority: RpcFramePriority.Request,
            timeBudgetTicks: 5000,
            metadata: reqMeta);

        var seq = new ReadOnlySequence<byte>(writer.WrittenMemory);
        Ensure(ProtocolV3FrameParser.TryReadFrame(ref seq, limits, out var header, out var payload),
            "Protocol v3 request frame must parse cleanly");
        Ensure(header.Type == ProtocolV2FrameType.Request &&
               header.Priority == RpcFramePriority.Request &&
               header.RequestId == 99 &&
               (header.Flags & (ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.HasMetadata))
                   == (ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.HasMetadata),
            "Protocol v3 request header must preserve type, priority, flags, and requestId");
        Ensure(ProtocolV3FrameParser.TryReadRouteId(ref payload, out var decodedRoute) && decodedRoute == routeId,
            "Protocol v3 request must decode exact 8-byte RpcRouteId");
        Ensure(payload.Length >= sizeof(long), "time budget ticks must be present");
        payload = payload.Slice(sizeof(long));
        var parsedReqMeta = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, header.Flags, limits.MaxMetadataBytes);
        Ensure(parsedReqMeta is { Count: 1 } && parsedReqMeta[0].Key == "trace-id" && parsedReqMeta[0].Value == "abc-123" &&
               payload.ToArray().SequenceEqual("hello"u8.ToArray()),
            "Protocol v3 request metadata and payload must roundtrip");

        // 2. Protocol v2 magic (0x89) must fail fast with Unimplemented on Protocol v3 parser.
        var v2Bytes = new byte[ProtocolV3Constants.HeaderBytes];
        v2Bytes[0] = ProtocolV2Constants.Magic;
        var v2Seq = new ReadOnlySequence<byte>(v2Bytes);
        var v2Failure = Capture(() => ProtocolV3FrameParser.TryReadFrame(ref v2Seq, limits, out _, out _));
        Ensure(v2Failure.Code == SharpLinkErrorCode.Unimplemented,
            "Protocol v3 parser must reject Protocol v2 magic 0x89 with Unimplemented");

        // 3. Optional Response Metadata (0 bytes when absent, bounded when present) & StreamComplete BulkStream invariant.
        writer.Clear();
        ProtocolV3FrameWriter.WriteResponseFrame(writer, requestId: 101, body: "ok"u8);
        Ensure(writer.WrittenCount == ProtocolV3Constants.HeaderBytes + 2,
            "response without metadata must write 0 extra metadata bytes");
        var respSeq = new ReadOnlySequence<byte>(writer.WrittenMemory);
        Ensure(ProtocolV3FrameParser.TryReadFrame(ref respSeq, limits, out var respHeader, out var respPayload) &&
               (respHeader.Flags & ProtocolV2FrameFlags.HasMetadata) == 0 &&
               ProtocolV3FrameParser.ReadOptionalMetadata(ref respPayload, respHeader.Flags, limits.MaxMetadataBytes) is null &&
               respPayload.ToArray().SequenceEqual("ok"u8.ToArray()),
            "response without metadata must incur zero metadata overhead");

        writer.Clear();
        var respMeta = new SharpLinkMetadata(new KeyValuePair<string, string>("x-server", "node-a"));
        ProtocolV3FrameWriter.WriteResponseFrame(writer, requestId: 102, body: "ok"u8, responseMetadata: respMeta);
        var respMetaSeq = new ReadOnlySequence<byte>(writer.WrittenMemory);
        Ensure(ProtocolV3FrameParser.TryReadFrame(ref respMetaSeq, limits, out respHeader, out respPayload),
            "response with metadata must parse");
        var decodedRespMeta = ProtocolV3FrameParser.ReadOptionalMetadata(ref respPayload, respHeader.Flags, limits.MaxMetadataBytes);
        Ensure(decodedRespMeta is { Count: 1 } && decodedRespMeta[0].Value == "node-a" &&
               respPayload.ToArray().SequenceEqual("ok"u8.ToArray()),
            "optional response metadata must roundtrip alongside body");

        var oversizeMetaFailure = Capture(() =>
            ProtocolV3FrameWriter.WriteResponseFrame(new ArrayBufferWriter<byte>(), 103, "x"u8, responseMetadata: respMeta, maxMetadataBytes: 4));
        Ensure(oversizeMetaFailure.Code == SharpLinkErrorCode.ResourceExhausted,
            "oversized response metadata must fail with ResourceExhausted");

        writer.Clear();
        ProtocolV3FrameWriter.WriteStreamCompleteFrame(writer, requestId: 104, streamId: 3, trailers: respMeta);
        var scSeq = new ReadOnlySequence<byte>(writer.WrittenMemory);
        Ensure(ProtocolV3FrameParser.TryReadFrame(ref scSeq, limits, out var scHeader, out var scPayload) &&
               scHeader.Type == ProtocolV2FrameType.StreamComplete &&
               scHeader.Priority == RpcFramePriority.BulkStream,
            "StreamComplete must carry BulkStream priority to preserve same-lane FIFO");
        scPayload = scPayload.Slice(sizeof(ushort));
        var decodedTrailers = ProtocolV3FrameParser.ReadOptionalMetadata(ref scPayload, scHeader.Flags, limits.MaxMetadataBytes);
        Ensure(decodedTrailers is { Count: 1 } && decodedTrailers[0].Key == "x-server",
            "StreamComplete trailers must roundtrip cleanly");

        // 4. Production handshake frames, capabilities and contract bindings.
        VerifyHandshakeBindings(limits);

        // 5. CoalescedRouteBinder: 16 concurrent callers coalesce into 1 bind, independent caller cancellation.
        var binder = new CoalescedRouteBinder();
        var bindCalls = 0;
        var bindGate = new TaskCompletionSource<RpcRouteId[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelOne = new CancellationTokenSource();
        var canceledTask = binder.EnsureRouteAsync(
            500, 0,
            _ => { Interlocked.Increment(ref bindCalls); return new ValueTask<RpcRouteId[]>(bindGate.Task); },
            cancelOne.Token).AsTask();
        var peerTasks = Enumerable.Range(0, 15).Select(_ => binder.EnsureRouteAsync(
            500, 0,
            _ => { Interlocked.Increment(ref bindCalls); return new ValueTask<RpcRouteId[]>(bindGate.Task); }).AsTask()).ToArray();

        cancelOne.Cancel();
        var canceledObserved = false;
        try { canceledTask.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { canceledObserved = true; }
        Ensure(canceledObserved, "canceling one caller must cancel only that waiter");

        var expectedAutoRoute = RpcRouteId.Pack(5, 9);
        bindGate.SetResult([expectedAutoRoute]);
        var resolved = Task.WhenAll(peerTasks).GetAwaiter().GetResult();
        Ensure(Volatile.Read(ref bindCalls) == 1 && resolved.All(r => r == expectedAutoRoute) &&
               binder.TryGetRoute(500, 0, out var cached) && cached == expectedAutoRoute,
            "16 concurrent cold-path callers must coalesce into 1 bind and populate hot-path cache");

        // 6. DualGenerationCanaryRouter: weighted split, atomic rollback, promotion, and additive compatibility.
        var r1 = RpcRouteId.Pack(1, 1);
        var r2 = RpcRouteId.Pack(2, 2);
        var router = new DualGenerationCanaryRouter(r1);
        router.SetCanarySplit(r2, canaryWeightPercent: 25);
        var r2Hits = 0;
        for (var i = 0; i < 100; i++)
        {
            if (router.SelectRoute() == r2)
                r2Hits++;
        }
        Ensure(r2Hits == 25, "canary router must honor 25% R2 traffic split deterministically");
        router.RollbackToPrimary();
        Ensure(router.CanaryWeightPercent == 0 && router.SelectRoute() == r1,
            "atomic rollback must route 100% back to R1 immediately");
        router.SetCanarySplit(r2, 100);
        var retired = router.PromoteCanaryToPrimary();
        Ensure(retired == r1 && router.PrimaryRoute == r2 && router.SelectRoute() == r2,
            "promoting canary must make R2 primary and return retired R1 handle");

        var clientMethods = new Dictionary<long, ulong> { [1] = 0xAA, [2] = 0xBB };
        var serverAdditive = new Dictionary<long, ulong> { [1] = 0xAA, [2] = 0xBB, [3] = 0xCC };
        var serverBreaking = new Dictionary<long, ulong> { [1] = 0xAA, [2] = 0xFF };
        Ensure(DualGenerationCanaryRouter.IsAdditiveMethodCompatible(clientMethods, serverAdditive) &&
               !DualGenerationCanaryRouter.IsAdditiveMethodCompatible(clientMethods, serverBreaking),
            "additive method compatibility must accept new methods and reject signature drift");
    }

    private static void VerifyHandshakeBindings(SharpLinkProtocolOptions limits)
    {
        var client = ProtocolV2ContractManifestNegotiation.CreateImplementedPolicy(
            limits.MaxFramePayloadBytes, 1024, 2048, [], enableVersionCoordination: true, enablePeerRpc: true);
        var server = ProtocolV2ContractManifestNegotiation.CreateImplementedPolicy(
            4096, 1024, 2048, [], enableSessionRefresh: false, enableVersionCoordination: true, enablePeerRpc: true);
        var request = ProtocolV2Negotiator.CreateClientOffer(client, ProtocolV2Capabilities.ContractManifest,
            "token"u8.ToArray(), responseCompressionPreferenceGeneration: 42, allowResponseCompression: false);
        var required = new HandshakeBinding(new(1001, new(1, 2), default), [new(101, 11), new(102, 22)], true);
        var optional = new HandshakeBinding(new(1002, new(3, 4), default), [new(103, 33)], false);
        var offer = new HandshakeOffer(new[] { required, optional }, default);

        using var outgoing = new PooledByteBufferWriter();
        var token = ProtocolV2FrameWriter.BeginFrame(outgoing, ProtocolV2FrameType.HandshakeRequest,
            ProtocolV2FrameFlags.None, 0);
        ProtocolV2PayloadCodec.WriteHandshakeRequest(outgoing, request, limits);
        offer.Write(outgoing, limits.MaxHandshakeBindEntries);
        ProtocolV2FrameWriter.EndFrame(outgoing, token);
        var bytes = new ReadOnlySequence<byte>(outgoing.WrittenMemory);
        Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, out var header, out var payload) &&
               header.Type == ProtocolV2FrameType.HandshakeRequest && bytes.IsEmpty, "complete v3 handshake request");
        var decoded = ProtocolV2PayloadCodec.ReadHandshakeRequest(payload, limits, out var declarations);
        Ensure(decoded.RequiredCapabilities == ProtocolV2Capabilities.ContractManifest &&
               decoded.SupportedCapabilities == client.SupportedCapabilities &&
               decoded.AuthenticationPayload.Span.SequenceEqual("token"u8) &&
               decoded.ResponseCompressionPreferenceGeneration == 42 && !decoded.AllowResponseCompression,
            "the wire offer preserves credentials, capabilities and compression preferences");
        Ensure(declarations.Desired.Length == 2 &&
               declarations.Desired.Span[0].Required && declarations.Desired.Span[0].Bind == required.Bind &&
               declarations.Desired.Span[0].Methods.AsSpan().SequenceEqual(required.Methods) &&
               !declarations.Desired.Span[1].Required && declarations.Desired.Span[1].Bind == optional.Bind &&
               declarations.Desired.Span[1].Methods.AsSpan().SequenceEqual(optional.Methods),
            "both piggyback declarations preserve their order, hashes, method signatures and required flags");
        var tighter = new SharpLinkProtocolOptions { MaxHandshakeBindEntries = 2 };
        Ensure(Capture(() => ProtocolV2PayloadCodec.ReadHandshakeRequest(payload, tighter)).Code ==
               SharpLinkErrorCode.ProtocolViolation, "two declarations with three methods exceed a two-method budget");

        var negotiation = ProtocolV2Negotiator.NegotiateServer(decoded, server);
        var authority = new VersionSessionAuthority(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        RpcMethodRoute[] routes = [new(101, RpcRouteId.Pack(1, 1)), new(102, RpcRouteId.Pack(2, 2))];
        var bound = new ContractBindAck(ContractBindStatus.Bound, required.Bind.Contract, required.Bind.Hash,
            authority, ContractBindingWire.BindingId(0, 1), new(Guid.NewGuid(), 1), routes);
        var missing = new ContractBindAck(ContractBindStatus.Missing, optional.Bind.Contract, optional.Bind.Hash,
            authority, 0, default);
        using var incoming = new PooledByteBufferWriter();
        token = ProtocolV2FrameWriter.BeginFrame(incoming, ProtocolV2FrameType.HandshakeResponse,
            ProtocolV2FrameFlags.None, 0);
        ProtocolV2PayloadCodec.WriteHandshakeResponse(incoming, negotiation.Response);
        HandshakeOffer.WriteResults(incoming, [bound, missing]);
        ProtocolV2FrameWriter.EndFrame(incoming, token);
        bytes = new ReadOnlySequence<byte>(incoming.WrittenMemory);
        Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, out header, out var reply) &&
               header.Type == ProtocolV2FrameType.HandshakeResponse && bytes.IsEmpty, "complete v3 handshake response");
        var response = ProtocolV2PayloadCodec.ReadHandshakeResponse(reply, limits, out var results);
        var options = ProtocolV2Negotiator.ValidateServerResponse(request, response, client);
        Ensure(options.Capabilities == (client.SupportedCapabilities & server.SupportedCapabilities) &&
               options.MaxFramePayloadBytes == 4096 && (options.Capabilities & ProtocolV2Capabilities.SessionRefresh) == 0,
            "the response selects only common capabilities and the smaller frame limit");
        var bits = BinaryPrimitives.ReadUInt64LittleEndian(reply.FirstSpan[sizeof(ushort)..]);
        Ensure((bits & (ulong)ContractBindingWire.CoordinationCapability) == 1UL << 7 &&
               (bits & (ulong)ContractBindingWire.TargetDeclarationCapability) == 1UL << 8 &&
               (bits & (ulong)ProtocolV2Capabilities.PeerBidirectionalRpc) == 1UL << 11,
            "the v3 wire bit assignments for coordination, target declaration and Peer RPC must remain stable");
        Ensure(results.Length == 2 && results[0].Status == ContractBindStatus.Bound &&
               results[0].Authority == authority && results[0].BindingId == bound.BindingId &&
               results[0].Target == bound.Target && results[0].Routes.AsSpan().SequenceEqual(routes) &&
               results[1] == missing, "the route table and optional missing receipt round trip on the same session");
        required.Verify(results[0]);
        optional.Verify(results[1]);
        var nowRequired = optional with { Required = true };
        Ensure(Capture(() => nowRequired.Verify(results[1])).Code == SharpLinkErrorCode.FailedPrecondition,
            "a missing required contract must fail the handshake");
    }

    private static async Task VerifySymmetricPeerRpcChaosAndIsolationAsync()
    {
        // 1. Unidirectional zero-tax check + odd/even RequestId parity enforcement.
        var uniA = new Pipe();
        var uniB = new Pipe();
        await using (var uniDialer = new SymmetricPeerSession("uni-d", "d", PeerTransportRole.Dialer, uniB.Reader, uniA.Writer, enableBidirectionalInbound: false))
        await using (var uniListener = new SymmetricPeerSession("uni-l", "l", PeerTransportRole.Listener, uniA.Reader, uniB.Writer, enableBidirectionalInbound: true))
        {
            Ensure(!uniDialer.HasInboundDispatchAllocated && !uniDialer.IsBidirectionalEnabled,
                "unidirectional peer session must not allocate inbound dispatch tables");
            Ensure((uniDialer.AllocateOutboundRequestId() & 1UL) == 1UL &&
                   (uniListener.AllocateOutboundRequestId() & 1UL) == 0UL,
                "Dialer must allocate odd RequestIds and Listener must allocate even RequestIds");
        }
        await uniA.Writer.CompleteAsync();
        await uniA.Reader.CompleteAsync();
        await uniB.Writer.CompleteAsync();
        await uniB.Reader.CompleteAsync();

        // 2. Reentrant Anti-Deadlock Chaos + Concurrent 64 KiB Bulk Stream (Exp 2 verification).
        var d2l = new Pipe();
        var l2d = new Pipe();
        await using (var dialer = new SymmetricPeerSession(
            "chaos-d", "worker-1", PeerTransportRole.Dialer, l2d.Reader, d2l.Writer,
            enableBidirectionalInbound: true, maxInboundConcurrentCalls: 4, normalSendQueueBudgetBytes: 16 * 1024))
        await using (var listener = new SymmetricPeerSession(
            "chaos-l", "hub-1", PeerTransportRole.Listener, d2l.Reader, l2d.Writer,
            enableBidirectionalInbound: true, maxInboundConcurrentCalls: 4, normalSendQueueBudgetBytes: 16 * 1024))
        {
            var dialerCallbackRoute = dialer.RegisterInboundHandler(static ctx =>
            {
                var v = BinaryPrimitives.ReadInt32LittleEndian(ctx.Payload.Span);
                var reply = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(reply, v * 2);
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(reply);
            });

            var listenerWorkRoute = listener.RegisterInboundHandler(async ctx =>
            {
                // Listener invokes reverse RPC back onto Dialer while holding an inbound admission slot!
                var cbResult = await ctx.Session.InvokeRawAsync(dialerCallbackRoute, ctx.Payload, RpcFramePriority.Request, ctx.CancellationToken)
                    .ConfigureAwait(false);
                var doubled = BinaryPrimitives.ReadInt32LittleEndian(cbResult.Span);
                var finalBytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(finalBytes, doubled + 1);
                return finalBytes;
            });

            var streamPayload = new byte[64 * 1024];
            for (var i = 0; i < streamPayload.Length; i++)
                streamPayload[i] = (byte)(i * 31 + 7);

            for (var round = 0; round < 5; round++)
            {
                var streamReqId = (ulong)(100_000 + round * 2);
                var receiveStreamTask = dialer.WaitForInboundStreamAsync(streamReqId);
                var sendStreamTask = listener.SendBulkStreamAsync(streamReqId, streamId: 1, streamPayload, chunkSize: 2048).AsTask();

                var calls = Enumerable.Range(1, 16).Select(async idx =>
                {
                    var req = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(req, idx + round * 100);
                    var resp = await dialer.InvokeRawAsync(listenerWorkRoute, req).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                    var got = BinaryPrimitives.ReadInt32LittleEndian(resp.Span);
                    Ensure(got == (idx + round * 100) * 2 + 1, "reentrant bidirectional response mismatch");
                }).ToArray();

                await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
                await sendStreamTask.WaitAsync(TimeSpan.FromSeconds(15));
                var receivedStream = await receiveStreamTask.WaitAsync(TimeSpan.FromSeconds(15));
                Ensure(receivedStream.SequenceEqual(streamPayload),
                    "concurrent 64 KiB reverse bulk stream must arrive intact without early StreamComplete truncation");
            }
        }
        await d2l.Writer.CompleteAsync();
        await d2l.Reader.CompleteAsync();
        await l2d.Writer.CompleteAsync();
        await l2d.Reader.CompleteAsync();

        // 3. Multi-peer targeted addressing isolation (10 peers x 50 calls = 500 calls, 0 cross-peer leakage).
        var registry = new SharpLinkPeerRegistry();
        var peerPairs = new List<(Pipe P1, Pipe P2, SymmetricPeerSession Dialer, SymmetricPeerSession Listener, RpcRouteId Route, string PeerId)>();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var peerId = $"edge-node-{i}";
                var p1 = new Pipe();
                var p2 = new Pipe();
                var dialer = new SymmetricPeerSession($"d-{i}", peerId, PeerTransportRole.Dialer, p2.Reader, p1.Writer);
                var listener = new SymmetricPeerSession($"l-{i}", peerId, PeerTransportRole.Listener, p1.Reader, p2.Writer);
                var expectedBytes = Encoding.UTF8.GetBytes(peerId);
                var route = dialer.RegisterInboundHandler(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(expectedBytes));
                registry.Register(listener);
                peerPairs.Add((p1, p2, dialer, listener, route, peerId));
            }

            Ensure(registry.ActivePeerCount == 10 && registry.ActiveSessionCount == 10,
                "peer registry must track all 10 distinct peer identities");

            var isolationTasks = new List<Task>(500);
            foreach (var pair in peerPairs)
            {
                for (var c = 0; c < 50; c++)
                {
                    var expectedPeer = pair.PeerId;
                    var route = pair.Route;
                    isolationTasks.Add(Task.Run(async () =>
                    {
                        Ensure(registry.TryGetSession(expectedPeer, out var session) && session is not null,
                            "registry must locate exact target peer");
                        var resp = await ((IRawPeerSession)session!).InvokeRawAsync(route, ReadOnlyMemory<byte>.Empty)
                            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                        Ensure(Encoding.UTF8.GetString(resp.Span) == expectedPeer,
                            "targeted reverse RPC must never leak across distinct peers");
                    }));
                }
            }
            await Task.WhenAll(isolationTasks).WaitAsync(TimeSpan.FromSeconds(15));

            foreach (var pair in peerPairs)
                Ensure(registry.Unregister(pair.Listener), "unregistering active peer must succeed");
            Ensure(registry.ActivePeerCount == 0 && registry.ActiveSessionCount == 0,
                "registry must be empty after all peers unregister");
        }
        finally
        {
            foreach (var pair in peerPairs)
            {
                await pair.Dialer.DisposeAsync();
                await pair.Listener.DisposeAsync();
                await pair.P1.Writer.CompleteAsync();
                await pair.P1.Reader.CompleteAsync();
                await pair.P2.Writer.CompleteAsync();
                await pair.P2.Reader.CompleteAsync();
            }
        }

        // 4. Simultaneous bidirectional GoAway drain (16 in-flight calls complete; post-GoAway calls rejected).
        var g1 = new Pipe();
        var g2 = new Pipe();
        await using (var dialer = new SymmetricPeerSession("go-d", "d", PeerTransportRole.Dialer, g2.Reader, g1.Writer))
        await using (var listener = new SymmetricPeerSession("go-l", "l", PeerTransportRole.Listener, g1.Reader, g2.Writer))
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlightStarted = 0;
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async ValueTask<ReadOnlyMemory<byte>> SlowEcho(PeerInboundCallContext ctx)
            {
                if (Interlocked.Increment(ref inFlightStarted) == 16)
                    allStarted.TrySetResult();
                await gate.Task.ConfigureAwait(false);
                return ctx.Payload;
            }

            var dRoute = dialer.RegisterInboundHandler(SlowEcho);
            var lRoute = listener.RegisterInboundHandler(SlowEcho);

            var inflight = new List<Task<ReadOnlyMemory<byte>>>(16);
            for (var i = 0; i < 8; i++)
            {
                inflight.Add(dialer.InvokeRawAsync(lRoute, new byte[] { (byte)i }).AsTask());
                inflight.Add(listener.InvokeRawAsync(dRoute, new byte[] { (byte)(100 + i) }).AsTask());
            }

            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var goAwayD = dialer.InitiateGoAwayAsync().AsTask();
            var goAwayL = listener.InitiateGoAwayAsync().AsTask();

            var postGoAwayRejected = false;
            try { await dialer.InvokeRawAsync(lRoute, new byte[] { 1 }); }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.Unavailable) { postGoAwayRejected = true; }
            Ensure(postGoAwayRejected, "new outbound calls after GoAway must fail with Unavailable");

            gate.SetResult();
            await Task.WhenAll(inflight).WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(goAwayD, goAwayL).WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(dialer.ActiveInboundCallCount == 0 && dialer.ActiveOutboundCallCount == 0 &&
                   listener.ActiveInboundCallCount == 0 && listener.ActiveOutboundCallCount == 0,
                "simultaneous bidirectional GoAway must drain all 16 in-flight calls cleanly");
        }
        await g1.Writer.CompleteAsync();
        await g1.Reader.CompleteAsync();
        await g2.Writer.CompleteAsync();
        await g2.Reader.CompleteAsync();
    }

    private static async Task VerifySchemaIntrospectionTranscodingAndJsonRpcAsync()
    {
        // Build a nested pure-data contract schema: Pricing.Quote(OrderDto) -> QuoteResult.
        var types = new SchemaTypeDescriptor[]
        {
            new("int64", SchemaTypeKind.Int64),                                 // 0
            new("string", SchemaTypeKind.String),                               // 1
            new("float64", SchemaTypeKind.Float64),                             // 2
            new("nullable_float64", SchemaTypeKind.Nullable, ElementTypeIndex: 2), // 3
            new("LineItem", SchemaTypeKind.Struct, Fields: new SchemaFieldDescriptor[]
            {
                new(0, "sku", 1),
                new(1, "price", 2)
            }),                                                                 // 4
            new("LineItem[]", SchemaTypeKind.Array, ElementTypeIndex: 4),       // 5
            new("OrderDto", SchemaTypeKind.Struct, Fields: new SchemaFieldDescriptor[]
            {
                new(0, "orderId", 0),
                new(1, "customer", 1),
                new(2, "items", 5),
                new(3, "discount", 3)
            }),                                                                 // 6
            new("QuoteResult", SchemaTypeKind.Struct, Fields: new SchemaFieldDescriptor[]
            {
                new(0, "orderId", 0),
                new(1, "total", 2)
            })                                                                  // 7
        };
        var methods = new SchemaMethodDescriptor[]
        {
            new("Quote", 101, 0x11223344UL, RequestTypeIndex: 6, ResponseTypeIndex: 7),
            new("Notify", 102, 0x55667788UL, RequestTypeIndex: 0, ResponseTypeIndex: -1, IsOneWay: true)
        };
        var schema = new SharpLinkContractSchema("Pricing", "1.0.0", 42, types, methods);
        SharpLinkSchemaValidator.Validate(schema);

        // 1. Adversarial schemas must fail-closed (oversize, cycle, deep nesting, unknown kind).
        var oversizeFail = Capture(() => SharpLinkSchemaValidator.Validate(
            schema, new SharpLinkSchemaValidationOptions { MaxSchemaBytes = 64 }, serializedByteLength: 128));
        Ensure(oversizeFail.Code == SharpLinkErrorCode.ResourceExhausted,
            "oversized schema must fail-closed with ResourceExhausted");

        var cyclicSchema = new SharpLinkContractSchema("BadCycle", "1.0", 1,
            [new("NodeA", SchemaTypeKind.Nullable, ElementTypeIndex: 1), new("NodeB", SchemaTypeKind.Array, ElementTypeIndex: 0)],
            []);
        var cycleFail = Capture(() => SharpLinkSchemaValidator.Validate(cyclicSchema));
        Ensure(cycleFail.Code == SharpLinkErrorCode.ProtocolViolation,
            "cyclic schema graph must fail-closed with ProtocolViolation");

        var deepTypes = new SchemaTypeDescriptor[10];
        deepTypes[0] = new("leaf", SchemaTypeKind.Int32);
        for (var i = 1; i < deepTypes.Length; i++)
            deepTypes[i] = new($"wrap{i}", SchemaTypeKind.Nullable, ElementTypeIndex: i - 1);
        var depthFail = Capture(() => SharpLinkSchemaValidator.Validate(
            new SharpLinkContractSchema("Deep", "1.0", 2, deepTypes, []),
            new SharpLinkSchemaValidationOptions { MaxNestingDepth = 4 }));
        Ensure(depthFail.Code == SharpLinkErrorCode.ResourceExhausted,
            "schema exceeding MaxNestingDepth must fail-closed with ResourceExhausted");

        var unknownKindFail = Capture(() => SharpLinkSchemaValidator.Validate(
            new SharpLinkContractSchema("BadKind", "1.0", 3, [new("X", (SchemaTypeKind)255)], [])));
        Ensure(unknownKindFail.Code == SharpLinkErrorCode.ProtocolViolation,
            "unknown SchemaTypeKind must fail-closed with ProtocolViolation");

        // 2. Mode 2b streaming JSON <-> SharpPack transcoding (reordered object keys == positional array bytes).
        var namedJson = """{"discount":0.1,"items":[{"price":12.5,"sku":"A1"},{"price":7.5,"sku":"B2"}],"customer":"alice","orderId":7001}"""u8;
        var positionalJson = """[7001,"alice",[["A1",12.5],["B2",7.5]],0.1]"""u8;
        var binNamed = new ArrayBufferWriter<byte>();
        var binPositional = new ArrayBufferWriter<byte>();
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(namedJson, schema, 6, binNamed);
        StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(positionalJson, schema, 6, binPositional);
        Ensure(binNamed.WrittenSpan.SequenceEqual(binPositional.WrittenSpan),
            "named JSON with arbitrary key order must transcode to identical positional SharpPack bytes");

        var roundtripJsonBuf = new ArrayBufferWriter<byte>();
        using (var jw = new Utf8JsonWriter(roundtripJsonBuf))
            StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(binNamed.WrittenSpan, schema, 6, jw);
        using (var parsed = JsonDocument.Parse(roundtripJsonBuf.WrittenMemory))
        {
            var root = parsed.RootElement;
            Ensure(root.GetProperty("orderId").GetInt64() == 7001 &&
                   root.GetProperty("customer").GetString() == "alice" &&
                   root.GetProperty("items").GetArrayLength() == 2 &&
                   Math.Abs(root.GetProperty("discount").GetDouble() - 0.1) < 1e-9,
                "binary-to-JSON transcoding must preserve all nested struct/array/nullable values");
        }

        // 3. JSON-RPC 2.0 boundary bridge: Unary, OneWay, Batch, opt-in schema introspection, $/cancelRequest, error mapping.
        var oneWayObserved = 0L;
        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlers = new Dictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>(StringComparer.Ordinal)
        {
            ["Quote"] = async (reqBin, ct) =>
            {
                Ensure(reqBin.Span[0] == 4, "an order must carry the four-member SharpPack object header");
                var orderId = BinaryPrimitives.ReadInt64LittleEndian(reqBin.Span[1..]);
                if (orderId == 9999)
                {
                    cancelStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                var outBytes = new byte[17];
                outBytes[0] = 2; // QuoteResult has two fields.
                BinaryPrimitives.WriteInt64LittleEndian(outBytes.AsSpan(1, 8), orderId);
                BinaryPrimitives.WriteInt64LittleEndian(outBytes.AsSpan(9, 8), BitConverter.DoubleToInt64Bits(42.5));
                return outBytes;
            },
            ["Notify"] = (reqBin, _) =>
            {
                Interlocked.Exchange(ref oneWayObserved, BinaryPrimitives.ReadInt64LittleEndian(reqBin.Span));
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }
        };

        // Introspection disabled by default.
        await using var defaultBridge = new JsonRpcBridgeDispatcher();
        defaultBridge.RegisterContract(schema, handlers);
        var deniedIntrospect = await defaultBridge.HandleMessageAsync(
            """{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}"""u8.ToArray());
        Ensure(deniedIntrospect is not null && Encoding.UTF8.GetString(deniedIntrospect).Contains("-32601", StringComparison.Ordinal),
            "schema introspection must be disabled by default");

        // Enabled introspection + Unary + OneWay + Batch + $/cancelRequest + server callback ID domain separation.
        await using var bridge = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { EnableSchemaIntrospection = true, MaxBatchSize = 2 });
        bridge.RegisterContract(schema, handlers);

        var unaryResp = await bridge.HandleMessageAsync(
            """{"jsonrpc":"2.0","id":10,"method":"Pricing.Quote","params":{"orderId":7001,"customer":"alice","items":[],"discount":null}}"""u8.ToArray());
        Ensure(unaryResp is not null &&
               Encoding.UTF8.GetString(unaryResp).Contains("\"orderId\":7001", StringComparison.Ordinal) &&
               Encoding.UTF8.GetString(unaryResp).Contains("\"total\":42.5", StringComparison.Ordinal),
            "JSON-RPC unary bridge must invoke binary handler and encode JSON result");

        var oneWayResp = await bridge.HandleMessageAsync(
            """{"jsonrpc":"2.0","method":"Pricing.Notify","params":8888}"""u8.ToArray());
        Ensure(oneWayResp is null && Volatile.Read(ref oneWayObserved) == 8888,
            "JSON-RPC notification must invoke OneWay handler without sending a reply");

        var schemaGet = await bridge.HandleMessageAsync(
            """{"jsonrpc":"2.0","id":11,"method":"sharplink.schema.get","params":{"contract":"Pricing"}}"""u8.ToArray());
        Ensure(schemaGet is not null && Encoding.UTF8.GetString(schemaGet).Contains("\"contractName\":\"Pricing\"", StringComparison.Ordinal),
            "opt-in sharplink.schema.get must return pure-data contract metadata");

        var oversizedBatch = await bridge.HandleMessageAsync(
            """[{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"},{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.list"},{"jsonrpc":"2.0","id":3,"method":"sharplink.schema.list"}]"""u8.ToArray());
        Ensure(oversizedBatch is not null && Encoding.UTF8.GetString(oversizedBatch).Contains("-32004", StringComparison.Ordinal),
            "oversized JSON-RPC batch must fail with -32004 (ResourceExhausted)");

        var slowCall = bridge.HandleMessageAsync(
            """{"jsonrpc":"2.0","id":77,"method":"Pricing.Quote","params":{"orderId":9999,"customer":"bob","items":[],"discount":null}}"""u8.ToArray()).AsTask();
        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = await bridge.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":77}}"""u8.ToArray());
        var canceledResp = await slowCall.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(canceledResp is not null &&
               Encoding.UTF8.GetString(canceledResp).Contains("-32001", StringComparison.Ordinal) &&
               Encoding.UTF8.GetString(canceledResp).Contains("\"Cancelled\"", StringComparison.Ordinal),
            "$/cancelRequest must cancel active request and map to -32001 Cancelled");

        Ensure(bridge.AllocateServerCallbackId() == "s:1" &&
               bridge.AllocateServerCallbackId() == "s:2" &&
               JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.DeadlineExceeded) == -32002 &&
               JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.AuthenticationRejected) == -32005 &&
               JsonRpcErrorCodeMapper.ToJsonRpcCode(SharpLinkErrorCode.AuthorizationDenied) == -32007,
            "server callback IDs must be domain-separated and SharpLinkErrorCode mappings must match RFC-004");
    }

    private static SharpLinkException Capture(Action action)
    {
        try
        {
            action();
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new InvalidOperationException("Expected SharpLinkException.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
