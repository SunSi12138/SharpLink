namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // A channel from CreateContractChannel keeps the normal lease size even
    // if its codec implements both interfaces used by generated requests.
    private interface IGeneratedProxySite { }

    internal partial class PreparedContractSite
    {
        ValueTask IRpcContractChannel.InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method, in TRequest request,
            IRpcCodec<TRequest> codec, in TStreams streams, SharpLinkMetadata? metadata, CancellationToken ct,
            SharpLinkParentDeadline parentDeadline)
            => InvokeOneWay(ValidateMethod(method), request, codec, streams, metadata, ct, parentDeadline);

        private ValueTask InvokeOneWay<TRequest, TStreams>(PreparedClientMethodFacts facts, in TRequest request,
            IRpcCodec<TRequest> codec, in TStreams streams, SharpLinkMetadata? metadata, CancellationToken ct,
            SharpLinkParentDeadline parentDeadline)
            where TStreams : struct, IRpcClientStreamWriter
        {
            ct.ThrowIfCancellationRequested();
            var method = facts.Descriptor;
            var prepared = CaptureSiteForCall(method, RpcMethodKind.OneWay);
            return _registration.Module is { } module
                ? SharpLinkModuleRpcChannel.InvokeOneWayWithModule(_client, module, method, request, codec, streams,
                    metadata ?? _metadata, ct, prepared, facts.MetricIdentity, parent: in parentDeadline,
                    localMethodSlot: facts.LocalMethodSlot)
                : _client.InvokeOneWay(method, request, codec, streams, metadata ?? _metadata, ct, prepared,
                    facts.MetricIdentity, parent: in parentDeadline,
                    oneWayPath: GetStaticOneWayPath(method.ClientStreamCount), localMethodSlot: facts.LocalMethodSlot);
        }

        private StaticOneWayPath GetStaticOneWayPath(int inputCount)
            => inputCount switch
            {
                0 => _plainOneWayPath,
                1 => StaticOneWayPath.SingleInput,
                _ => StaticOneWayPath.None
            };
    }

    // The generator advertises both interfaces for fixed OneWay payloads up to
    // 32 bytes. A custom proxy can also opt in. This is only an initial size hint,
    // so the writer can grow without calling user sizing code before serialization.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanSendSmallOneWay<TRequest>(IRpcCodec<TRequest> codec,
        StaticOneWayPath path, bool timed, SharpLinkMetadata? metadata)
        => path == StaticOneWayPath.GeneratedPlain && !timed && metadata is not { Count: > 0 } &&
            (ReferenceEquals(codec, RpcEmptyRequestCodec.Instance) ||
             codec is IRpcGeneratedUnaryClientRequest<TRequest> and IRpcSizedCodec<TRequest>);

    internal static IRpcByteBufferWriter RentSmallOneWayWriter(RpcSession session)
        => session.RuntimeContext.Buffers.RentForKnownFrame(
            checked(ProtocolV3Constants.HeaderBytes + session.NegotiatedMaxFramePayloadBytes), 64);

    // No metadata, deadline, input streams or pending entry. Keep this specialization
    // outside SendRpcCall so other call shapes retain their existing dispatch.
    private static ValueTask SendSmallOneWay<TRequest>(RpcSession session, PreparedContractRoute binding,
        long methodId, int localMethodSlot, long requestId, in TRequest request, IRpcCodec<TRequest> codec)
    {
        if (!binding.IsOpenOn(session))
            binding = binding.RequireKeptRoute(session);
        var writer = RentSmallOneWayWriter(session);
        try
        {
            using var packet = writer.BeginPlainOneWay(unchecked((ulong)requestId), binding.GetRouteId(methodId, localMethodSlot));
            codec.Serialize(request, writer);
        }
        catch
        {
            session.RuntimeContext.Buffers.Return(writer);
            throw;
        }

        // Preparation and admission each take ownership even when they fail.
        var prepared = session.PrepareOutboundFrame(writer, CancellationToken.None);
        if (!session.TryEnqueuePreparedRequest(binding, prepared, false, CancellationToken.None, null,
                out var emission, out var rejection))
            throw rejection!;
        return emission;
    }
}
