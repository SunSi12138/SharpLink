using System.Reflection;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Sdk;

namespace SharpLink.ReferenceRooting.PackageClient;

// Observe the generated proxy's actual arguments, without relying on the private names
// of the generated classes. Forward each call over the real prepared package channel.
internal sealed class ProjectionChannel(IRpcContractChannel inner, CancellationToken token) : IRpcContractChannel
{
    public IRpcRuntimeContext RuntimeContext => inner.RuntimeContext;
    internal Dictionary<long, RpcMethodDescriptor> Methods { get; } = [];
    internal IAsyncEnumerable<int>[] ExpectedInputs { get; set; } = [];
    internal int[]? ExpectedWeights { get; set; }
    private readonly List<(IRpcClientStreamWriter Writer, IAsyncEnumerable<int>[] Inputs)> _uploads = [];

    public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => inner.PrepareAsync(timeout, cancellationToken);

    public ValueTask<TResponse> InvokeUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline)
    {
        Record(method, RpcMethodKind.Unary, cancellationToken);
        return inner.InvokeUnaryAsync(method, request, requestCodec, responseCodec, metadata, cancellationToken, parentDeadline);
    }

    public ValueTask InvokeOneWayAsync<TRequest, TStreams>(RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline) where TStreams : struct, IRpcClientStreamWriter
    {
        Record(method, RpcMethodKind.OneWay, cancellationToken);
        return inner.InvokeOneWayAsync(method, request, requestCodec, streams, metadata, cancellationToken, parentDeadline);
    }

    public IAsyncEnumerable<TResponse> InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline)
    {
        Record(method, RpcMethodKind.ServerStreaming, cancellationToken);
        return inner.InvokeServerStreamingAsync(method, request, requestCodec, responseCodec, metadata, cancellationToken, parentDeadline);
    }

    public ValueTask<TResponse> InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline)
        where TStreams : struct, IRpcClientStreamWriter
    {
        Record(method, RpcMethodKind.ClientStreaming, cancellationToken);
        InspectInputs(request, streams);
        return inner.InvokeClientStreamingAsync(method, request, requestCodec, responseCodec, streams, metadata, cancellationToken, parentDeadline);
    }

    public IAsyncEnumerable<TResponse> InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline)
        where TStreams : struct, IRpcClientStreamWriter
    {
        Record(method, RpcMethodKind.DuplexStreaming, cancellationToken);
        InspectInputs(request, streams);
        return inner.InvokeDuplexStreamingAsync(method, request, requestCodec, responseCodec, streams, metadata, cancellationToken, parentDeadline);
    }

    private void Record(RpcMethodDescriptor method, RpcMethodKind kind, CancellationToken supplied)
    {
        if (method.Kind != kind || supplied != (kind == RpcMethodKind.Unary ? default : token) ||
            Methods.TryGetValue(method.MethodId, out var previous) && previous != method)
            throw new InvalidOperationException($"Unexpected proxy invocation for {method.MethodId}.");
        Methods[method.MethodId] = method;
    }

    private void InspectInputs<TRequest>(TRequest request, IRpcClientStreamWriter writer)
    {
        var fields = typeof(TRequest).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (ExpectedInputs.Length == 1 ? fields.Length != 0 :
            fields.Length != 1 || fields[0].Name != "weights" || fields[0].FieldType != typeof(int[]) ||
            new NullabilityInfoContext().Create(fields[0]).ReadState != NullabilityState.Nullable ||
            !ReferenceEquals(fields[0].GetValue(request), ExpectedWeights))
            throw new InvalidOperationException("Unexpected proxy request payload.");

        _uploads.Add((writer, ExpectedInputs));
    }

    internal async Task CheckStreamIdsAsync()
    {
        // The sink records stream identities only. The real transport remains the sole enumerator.
        foreach (var (writer, inputs) in _uploads)
        {
            var sink = new SlotSink();
            await writer.WriteAsync(sink, 1, token);
            if (sink.Slots.Count != inputs.Length)
                throw new InvalidOperationException("Unexpected number of proxy uploads.");
            for (var i = 0; i < inputs.Length; ++i)
            {
                if (!ReferenceEquals(inputs[i], sink.Slots[(ushort)(i + 1)]))
                    throw new InvalidOperationException($"Incorrect stream ID for schema slot {i}.");
            }
        }
    }

    private sealed class SlotSink : IRpcClientStreamSink
    {
        internal Dictionary<ushort, object> Slots { get; } = [];

        public Task SendClientStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, CancellationToken cancellationToken)
        {
            if (typeof(T) != typeof(int) || requestId != 1)
                throw new InvalidOperationException("Unexpected input stream projection.");
            Slots.Add(streamId, stream);
            return Task.CompletedTask;
        }
    }
}
