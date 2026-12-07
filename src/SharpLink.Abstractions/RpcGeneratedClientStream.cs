using System.ComponentModel;

namespace SharpLink.Abstractions;

/// <summary>Adapts a generated single-input writer to an eligible connection sink.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RpcGeneratedClientStream
{
    /// <summary>Writes the only client input, on wire stream 1.</summary>
    public static ValueTask SendSingleAsync<T>(
        IRpcClientStreamSink sink,
        long requestId,
        IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec,
        CancellationToken cancellationToken)
        => sink is IRpcClientStreamReceiptSink direct
            ? direct.SendClientStreamReceiptAsync(requestId, stream, codec, cancellationToken)
            : new ValueTask(sink.SendClientStreamAsync(requestId, 1, stream, codec, cancellationToken));
}

internal interface IRpcClientStreamReceiptSink
{
    ValueTask SendClientStreamReceiptAsync<T>(
        long requestId, IAsyncEnumerable<T> stream, IRpcCodec<T> codec, CancellationToken cancellationToken);
}
