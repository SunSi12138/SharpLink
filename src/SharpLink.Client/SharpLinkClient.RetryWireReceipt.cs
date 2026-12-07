namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // All successful values, including a no-payload default, have no error tag.
    // A deferred error is a result only for this private retry consumer.
    private readonly record struct RetryAttemptReceipt<T>(T? Response, ProtocolV2Error? Unavailable)
        : IRetryWireReceipt;

    // Reuse the existing per-logical-invocation admission observer as the
    // typed receive codec; do not allocate another adapter per attempt.
    private sealed class WireRetryOutcomeState<T>(
        SharpLinkClient client, RpcMethodDescriptor method, IRpcCodec<T> responseCodec)
        : AttemptOutcomeState(client, method), IUnavailableReceiptCodec<RetryAttemptReceipt<T>>
    {
        private readonly bool _responseNullable = method.ResponseNullable;

        public RetryAttemptReceipt<T> Deserialize(in ReadOnlySequence<byte> buffer)
            => new(responseCodec.Deserialize(buffer), Unavailable: null);

        public Exception? ValidateDecodedReceipt(in RetryAttemptReceipt<T> receipt)
            => !_responseNullable && default(T) is null && receipt.Response is null
                ? new SharpLinkException(SharpLinkErrorCode.DataLoss, "A non-nullable RPC response was null.")
                : null;

        public RetryAttemptReceipt<T> CreateUnavailableReceipt(in ProtocolV2Error error) => new(default, error);

        public void Serialize(in RetryAttemptReceipt<T> value, IBufferWriter<byte> buffer)
            => throw new NotSupportedException("A Retry response receipt is receive-only.");
    }
}
