namespace SharpLink.Runtime;

/// <summary>
/// Routes one encoded stream item to the Runtime-owned receive-stream dispatcher.
/// This is an engine boundary shared only with Runtime friend assemblies.
/// </summary>
internal interface IStreamDispatcher
{
    ValueTask DispatchAsync(ReadOnlySequence<byte> payload);

    void Complete(bool isError, string? errorMessage);

    void Complete(Exception? exception);
}

/// <summary>
/// Runtime dispatcher capability that returns flow-control credit only after a consumer takes an item.
/// </summary>
internal interface IStreamConsumptionAwareDispatcher : IStreamDispatcher
{
    ValueTask DispatchAsync(ReadOnlySequence<byte> payload, int encodedByteCount);

    void SetBytesConsumedCallback(
        Action<long, ushort, int>? callback,
        long requestId,
        ushort streamId);
}

// A generated input borrows a typed SPSC buffer for one generation. Its route
// owns admission, producer pins and receive credit throughout the call. This
// capability never registers another dispatcher or changes the route identity.
internal interface IInboundStreamBuffer
{
    long Generation { get; }
    bool TryActivate(PreAdmissionStreamDispatcher stream, long generation);
    ValueTask AppendAsync(ReadOnlySequence<byte> payload, int encodedByteCount);
    void Retire(long generation);
}
