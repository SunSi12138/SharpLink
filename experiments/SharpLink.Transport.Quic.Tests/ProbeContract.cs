using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

[RpcContract]
public interface IProbeService : IService
{
    ValueTask<int> EchoAsync(int operation, CancellationToken cancellationToken);

    ValueTask<int> NamedAsync(int operation, IAsyncEnumerable<byte[]> left,
        IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken);

    IAsyncEnumerable<byte[]> DuplexAsync(int operation, IAsyncEnumerable<byte[]> input,
        CancellationToken cancellationToken);
}

[RpcService]
public sealed class ProbeService : IProbeService
{
    public ValueTask<int> EchoAsync(int operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(operation);
    }

    public async ValueTask<int> NamedAsync(int operation, IAsyncEnumerable<byte[]> left,
        IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken)
    {
        await Task.WhenAll(Payload.ValidateAsync(left, operation, 1, cancellationToken),
            Payload.ValidateAsync(right, operation, 2, cancellationToken));
        return operation;
    }

    public async IAsyncEnumerable<byte[]> DuplexAsync(int operation, IAsyncEnumerable<byte[]> input,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var sequence = 0;
        await foreach (var item in input.WithCancellation(cancellationToken))
        {
            Payload.Validate(item, operation, 1, sequence++);
            yield return item;
        }
        Payload.VerifyCount(sequence);
    }
}

internal static class Payload
{
    private const int Count = 8;
    private const int Size = 4096;

    private static byte[] Create(int operation, int direction, int sequence)
    {
        var item = new byte[Size];
        BinaryPrimitives.WriteInt32LittleEndian(item, operation);
        item[4] = (byte)direction;
        item[5] = (byte)sequence;
        for (var i = 6; i < Size; i++)
            item[i] = unchecked((byte)(operation + 37 * direction + sequence + i));
        return item;
    }

    internal static async IAsyncEnumerable<byte[]> Generate(int operation, int direction,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        await Task.CompletedTask;
        for (var i = 0; i < Count; i++)
        {
            token.ThrowIfCancellationRequested();
            yield return Create(operation, direction, i);
        }
    }

    internal static void Validate(byte[] bytes, int operation, int direction, int sequence)
    {
        if (sequence >= Count || !bytes.AsSpan().SequenceEqual(Create(operation, direction, sequence)))
            throw new InvalidDataException($"Bad payload at operation {operation}, direction {direction}, item {sequence}.");
    }

    internal static void VerifyCount(int actual)
    {
        if (actual != Count)
            throw new InvalidDataException($"Expected {Count} items, received {actual}.");
    }

    internal static async Task ValidateAsync(IAsyncEnumerable<byte[]> items, int operation,
        int direction, CancellationToken token)
    {
        var sequence = 0;
        await foreach (var item in items.WithCancellation(token))
            Validate(item, operation, direction, sequence++);
        VerifyCount(sequence);
    }

    internal static async Task InvokeAsync(IProbeService service, string operation, int id, CancellationToken token)
    {
        switch (operation)
        {
            case "duplex":
                var replies = service.DuplexAsync(id, Generate(id, 1), token);
                await ValidateAsync(replies, id, 1, token);
                break;
            case "named":
                if (await service.NamedAsync(id, Generate(id, 1), Generate(id, 2), token) != id)
                    throw new InvalidDataException("Named response ID mismatch.");
                break;
            case "unary":
                if (await service.EchoAsync(id, token) != id)
                    throw new InvalidDataException("Unary response ID mismatch.");
                break;
            default:
                throw new ArgumentException("Unknown workload.", nameof(operation));
        }
    }
}
