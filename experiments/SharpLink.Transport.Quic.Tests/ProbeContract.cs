using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

[RpcContract]
public interface IProbeService : IService
{
    ValueTask<ProbeReply> EchoAsync(int operation, CancellationToken cancellationToken,
        SharpLinkCallContextValue context = default);

    ValueTask<ProbeReply> NamedAsync(int operation, IAsyncEnumerable<byte[]> left,
        IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken,
        SharpLinkCallContextValue context = default);

    IAsyncEnumerable<ProbeReply> DuplexAsync(int operation, IAsyncEnumerable<byte[]> input,
        CancellationToken cancellationToken, SharpLinkCallContextValue context = default);
}

public sealed class ProbeReply
{
    public int Operation { get; init; }
    public string Method { get; init; } = string.Empty;
    public bool Authenticated { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public byte[] Data { get; init; } = [];
}

[RpcService]
public sealed class ProbeService : IProbeService
{
    internal ProbeLedger? Ledger { get; init; }

    private static ProbeReply Reply(int operation, string method, SharpLinkCallContextValue context, byte[]? data = null)
        => new()
        {
            Operation = operation,
            Method = method,
            Authenticated = context.Authentication?.Subject == ProbeCredential.Subject,
            SessionId = context.SessionId ?? throw new InvalidDataException("Missing server session."),
            Data = data ?? []
        };

    public ValueTask<ProbeReply> EchoAsync(int operation, CancellationToken cancellationToken,
        SharpLinkCallContextValue context = default)
    {
        using var call = Ledger?.Begin(operation, "unary", context);
        cancellationToken.ThrowIfCancellationRequested();
        var reply = Reply(operation, "unary", context);
        call?.Complete();
        return ValueTask.FromResult(reply);
    }

    public async ValueTask<ProbeReply> NamedAsync(int operation, IAsyncEnumerable<byte[]> left,
        IAsyncEnumerable<byte[]> right, CancellationToken cancellationToken,
        SharpLinkCallContextValue context = default)
    {
        using var call = Ledger?.Begin(operation, "named", context);
        var counts = await Task.WhenAll(Payload.ValidateAsync(left, operation, 1, cancellationToken),
            Payload.ValidateAsync(right, operation, 2, cancellationToken));
        var reply = Reply(operation, "named", context);
        call?.Complete(left: counts[0], right: counts[1]);
        return reply;
    }

    public async IAsyncEnumerable<ProbeReply> DuplexAsync(int operation, IAsyncEnumerable<byte[]> input,
        [EnumeratorCancellation] CancellationToken cancellationToken, SharpLinkCallContextValue context = default)
    {
        using var call = Ledger?.Begin(operation, "duplex", context);
        var sequence = 0;
        var output = 0;
        await foreach (var item in input.WithCancellation(cancellationToken))
        {
            Payload.Validate(item, operation, 1, sequence++);
            yield return Reply(operation, "duplex", context, item);
            output++;
        }
        Payload.VerifyCount(sequence);
        call?.Complete(left: sequence, output: output);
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

    internal static async Task<int> ValidateAsync(IAsyncEnumerable<byte[]> items, int operation,
        int direction, CancellationToken token)
    {
        var sequence = 0;
        await foreach (var item in items.WithCancellation(token))
            Validate(item, operation, direction, sequence++);
        VerifyCount(sequence);
        return sequence;
    }

    internal static async Task<string> InvokeAsync(IProbeService service, string operation, int id,
        bool authenticated, CancellationToken token)
    {
        string Session(ProbeReply reply, int expected)
        {
            if (reply.Authenticated != authenticated)
                throw new InvalidDataException("Unexpected server authentication state.");
            if (reply.Operation != expected || reply.Method != operation || string.IsNullOrWhiteSpace(reply.SessionId))
                throw new InvalidDataException("Missing server session or wrong operation ID or method.");
            return reply.SessionId;
        }

        switch (operation)
        {
            case "duplex":
                string? session = null;
                var sequence = 0;
                var replies = service.DuplexAsync(id, Generate(id, 1), token);
                await foreach (var reply in replies.WithCancellation(token))
                {
                    var observed = Session(reply, id);
                    session ??= observed;
                    if (session != observed)
                        throw new InvalidDataException("Session changed during a duplex RPC.");
                    Validate(reply.Data, id, 1, sequence++);
                }
                VerifyCount(sequence);
                return session!;
            case "named":
                return Session(await service.NamedAsync(id, Generate(id, 1), Generate(id, 2), token), id);
            case "unary":
                return Session(await service.EchoAsync(id, token), id);
            default:
                throw new ArgumentException("Unknown workload.", nameof(operation));
        }
    }
}
