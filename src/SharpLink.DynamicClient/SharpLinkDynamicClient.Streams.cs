using System.Buffers;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

public sealed partial class SharpLinkDynamicClient
{
    /// <summary>Uploads one or more streams keyed by the exact parameter name, with a unary or one-way result.</summary>
    public async ValueTask<byte[]> InvokeClientStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> streams,
        ReadOnlyMemory<byte> utf8Arguments = default, SharpLinkMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var method = Resolve(methodName, true, false, cancellationToken);
        var inputs = Inputs(method, streams);
        var request = Request(method, utf8Arguments);
        if (method.Invocation.Kind == RpcMethodKind.OneWay)
        {
            await _channel.InvokeOneWayAsync(method.Invocation, request, RequestCodec.Instance,
                inputs, metadata, cancellationToken).ConfigureAwait(false);
            return "null"u8.ToArray();
        }
        if (!method.Invocation.HasResponsePayload)
        {
            await _channel.InvokeClientStreamingAsync(method.Invocation, request, RequestCodec.Instance,
                AckCodec.Instance, inputs, metadata, cancellationToken).ConfigureAwait(false);
            return "null"u8.ToArray();
        }
        return await _channel.InvokeClientStreamingAsync(method.Invocation, request, RequestCodec.Instance,
            method.Response, inputs, metadata, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a duplex invocation with concurrently produced, named UTF-8 JSON input streams.</summary>
    public IAsyncEnumerable<byte[]> InvokeDuplexStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> streams,
        ReadOnlyMemory<byte> utf8Arguments = default, SharpLinkMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        var method = Resolve(methodName, true, true, cancellationToken);
        var inputs = Inputs(method, streams);
        return _channel.InvokeDuplexStreamingAsync(method.Invocation, Request(method, utf8Arguments),
            RequestCodec.Instance, method.Response, inputs, metadata, cancellationToken);
    }

    private InputWriter Inputs(Method method, IReadOnlyDictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var fields = method.Schema.Streams!;
        if (streams.Count != fields.Count)
            throw Invalid($"Method '{method.Schema.Name}' expects exactly {fields.Count} input streams.");
        // Use ordinal matching even when callers pass a case-insensitive dictionary.
        var named = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>(streams, StringComparer.Ordinal);
        var items = new Input[fields.Count];
        foreach (var field in fields)
        {
            if (!named.TryGetValue(field.Name, out var source) || source is null)
                throw Invalid($"Missing input stream '{field.Name}'.");
            items[field.Slot] = new Input(source, new ValueCodec(Schema, field.TypeIndex, field.IsNullable));
        }
        return new(items);
    }

    private readonly record struct Input(IAsyncEnumerable<ReadOnlyMemory<byte>> Source, ValueCodec Codec);

    private readonly struct InputWriter(Input[] items) : IRpcClientStreamWriter
    {
        public ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            if (items.Length == 1)
                return new(sink.SendClientStreamAsync<ReadOnlyMemory<byte>>(requestId, 1, items[0].Source, items[0].Codec, cancellationToken));

            // Each producer uses the connection's own flow-control and cancellation path. Stream
            // IDs follow the declaration order and start at one, matching the generated stub.
            var uploads = new Task[items.Length];
            for (var i = 0; i < items.Length; i++)
                uploads[i] = sink.SendClientStreamAsync<ReadOnlyMemory<byte>>(requestId, checked((ushort)(i + 1)),
                    items[i].Source, items[i].Codec, cancellationToken);
            return new(Task.WhenAll(uploads));
        }

        public TWriter WithRequestInterceptors<TWriter>(RpcGeneratedUnaryInterceptors interceptors,
            SharpLinkUnaryCallContext context) where TWriter : struct, IRpcClientStreamWriter
        {
            if (typeof(TWriter) != typeof(InputWriter))
                throw new InvalidOperationException("Incompatible dynamic stream writer.");
            var wrapped = new Input[items.Length];
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                wrapped[i] = item with
                {
                    Source = interceptors.InterceptRequestMessages(item.Source, context, item.Codec.Nullable)
                };
            }
            return (TWriter)(object)new InputWriter(wrapped);
        }
    }

    private readonly record struct EncodedRequest(ReadOnlyMemory<byte> Bytes);

    private sealed class RequestCodec : IRpcCodec<EncodedRequest>, IRpcGeneratedUnaryClientRequest<EncodedRequest>
    {
        internal static readonly RequestCodec Instance = new();
        public void Serialize(in EncodedRequest value, IBufferWriter<byte> buffer) => buffer.Write(value.Bytes.Span);
        public EncodedRequest Deserialize(in ReadOnlySequence<byte> buffer) => new(buffer.ToArray());
        public ValueTask<TResponse> InterceptAsync<TResponse, TTerminal>(RpcGeneratedUnaryInterceptors chain,
            EncodedRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
            where TTerminal : struct, IRpcGeneratedUnaryTerminal<EncodedRequest, TResponse>
            => chain.InvokeAsync<EncodedRequest, TResponse, TTerminal>(request, context, terminal);
    }

    private sealed class AckCodec : IRpcCodec<SharpLinkNoResponse>
    {
        internal static readonly AckCodec Instance = new();
        public void Serialize(in SharpLinkNoResponse value, IBufferWriter<byte> buffer) { }
        public SharpLinkNoResponse Deserialize(in ReadOnlySequence<byte> buffer)
            => buffer.IsEmpty ? default : throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected ACK payload.");
    }

    private sealed class ValueCodec(SharpLinkContractSchema schema, int index, bool nullable)
        : IRpcCodec<byte[]>, IRpcCodec<ReadOnlyMemory<byte>>
    {
        internal bool Nullable { get; } = nullable;

        public void Serialize(in ReadOnlyMemory<byte> value, IBufferWriter<byte> buffer)
        {
            if (!Nullable && IsNull(value.Span))
                throw Invalid("This stream does not accept a null item.");
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(value.Span, schema, index, buffer);
        }

        public void Serialize(in byte[] value, IBufferWriter<byte> buffer)
            => Serialize((ReadOnlyMemory<byte>)value, buffer);

        ReadOnlyMemory<byte> IRpcCodec<ReadOnlyMemory<byte>>.Deserialize(in ReadOnlySequence<byte> buffer)
            => Deserialize(buffer);

        public byte[] Deserialize(in ReadOnlySequence<byte> buffer)
        {
            var json = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(json))
            {
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(
                    buffer.IsSingleSegment ? buffer.FirstSpan : buffer.ToArray(), schema, index, writer);
            }
            if (!Nullable && json.WrittenSpan.SequenceEqual("null"u8))
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "The remote value is unexpectedly null.");
            return json.WrittenSpan.ToArray();
        }

        private static bool IsNull(ReadOnlySpan<byte> value)
        {
            while (!value.IsEmpty && value[0] is 9 or 10 or 13 or 32) value = value[1..];
            return value.StartsWith("null"u8);
        }
    }
}
