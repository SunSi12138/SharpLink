using System.Buffers;
using System.Linq;
using System.Threading;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

public class ProtocolV2WireGenerationBoundaryTests
{
    [Test]
    public void PreviousMinorShouldBeRejectedDuringHandshake()
    {
        Ensure(
            ProtocolV2Constants.MinimumCompatibleMinorVersion == ProtocolV2Constants.MinorVersion,
            "the intentional DTO wire break must advance the current minor and compatibility floor together");
        var previousMinor = checked((ushort)(ProtocolV2Constants.MinimumCompatibleMinorVersion - 1));
        var policy = ProtocolV2NegotiationPolicy.Create(
            ProtocolV2Constants.MinorVersion,
            ProtocolV2Negotiator.AlwaysImplementedCapabilities,
            SharpLinkProtocolOptions.MinMaxFramePayloadBytes,
            1024,
            2048,
            Array.Empty<SharpLinkCompressionProviderBinding>());
        var offer = ProtocolV2Negotiator.CreateClientOffer(
            policy,
            ProtocolV2Capabilities.None,
            ReadOnlyMemory<byte>.Empty);

        var serverFailure = Capture(() => ProtocolV2Negotiator.NegotiateServer(
            offer with { MinorVersion = previousMinor },
            policy));
        Ensure(
            serverFailure.Code == SharpLinkErrorCode.Unimplemented,
            "the server must reject a previous wire-generation offer during handshake");

        var response = new ProtocolV2HandshakeResponse(
            offer.MinorVersion,
            ProtocolV2Capabilities.None,
            offer.MaxFramePayloadBytes,
            offer.StreamReceiveWindowBytes,
            offer.ConnectionReceiveWindowBytes);
        var clientFailure = Capture(() => ProtocolV2Negotiator.ValidateServerResponse(
            offer,
            response with { MinorVersion = previousMinor },
            policy));
        Ensure(
            clientFailure.Code == SharpLinkErrorCode.Unimplemented,
            "the client must reject a previous wire-generation response during handshake");

        VerifyProtocolV3FramingHandshakeAutoBindAndCanary();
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

        // 4. Zero-RTT Handshake piggyback binding + Required fail-fast + MaxHandshakeBindEntries DoS cap.
        writer.Clear();
        var hsReq = new ProtocolV3HandshakeRequest(
            ProtocolV3Constants.MinorVersion,
            ProtocolV3Capabilities.PeerRpc | ProtocolV3Capabilities.ResponseMetadata | ProtocolV3Capabilities.DualGenerationCanary,
            ProtocolV3Capabilities.Metadata,
            limits.MaxFramePayloadBytes,
            1024,
            2048,
            "token"u8.ToArray(),
            new[]
            {
                new ProtocolV3DesiredContractBind(1001, new ulong[] { 11, 22 }, Required: true),
                new ProtocolV3DesiredContractBind(1002, new ulong[] { 33 }, Required: false)
            });
        ProtocolV3HandshakeCodec.WriteHandshakeRequest(writer, hsReq, limits.MaxMetadataBytes);
        var decodedHsReq = ProtocolV3HandshakeCodec.ReadHandshakeRequest(
            new ReadOnlySequence<byte>(writer.WrittenMemory), limits.MaxMetadataBytes);
        Ensure(decodedHsReq.DesiredContracts.Length == 2 &&
               decodedHsReq.DesiredContracts.Span[0].Required &&
               decodedHsReq.DesiredContracts.Span[0].MethodSignatureHashes.Length == 2,
            "Protocol v3 handshake request piggyback entries must roundtrip");

        var bound = ProtocolV3HandshakeCodec.EvaluatePiggybackBinds(
            decodedHsReq.DesiredContracts.Span,
            static entry => entry.ContractId == 1001
                ? new ProtocolV3BoundContractResult(entry.ContractId, 1, null,
                    new[] { RpcRouteId.Pack(1, 1), RpcRouteId.Pack(2, 2) })
                : new ProtocolV3BoundContractResult(entry.ContractId, 0, SharpLinkErrorCode.NotFound, default));
        Ensure(bound.Length == 2 && bound[0].IsSuccess && bound[1].FailureCode == SharpLinkErrorCode.NotFound,
            "optional missing contract must allow partial zero-RTT handshake binding");

        var requiredFail = Capture(() => ProtocolV3HandshakeCodec.EvaluatePiggybackBinds(
            new[] { new ProtocolV3DesiredContractBind(9999, new ulong[] { 1 }, Required: true) },
            static entry => new ProtocolV3BoundContractResult(entry.ContractId, 0, SharpLinkErrorCode.NotFound, default)));
        Ensure(requiredFail.Code == SharpLinkErrorCode.FailedPrecondition,
            "missing required contract must fail handshake with FailedPrecondition");

        writer.Clear();
        var hsResp = new ProtocolV3HandshakeResponse(
            ProtocolV3Constants.MinorVersion,
            ProtocolV3Capabilities.PeerRpc | ProtocolV3Capabilities.ResponseMetadata,
            limits.MaxFramePayloadBytes,
            1024,
            2048,
            bound);
        ProtocolV3HandshakeCodec.WriteHandshakeResponse(writer, hsResp);
        var decodedHsResp = ProtocolV3HandshakeCodec.ReadHandshakeResponse(new ReadOnlySequence<byte>(writer.WrittenMemory));
        Ensure(decodedHsResp.BoundContracts.Length == 2 && decodedHsResp.BoundContracts.Span[0].RouteIds.Length == 2,
            "Protocol v3 handshake response bound routes must roundtrip");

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
