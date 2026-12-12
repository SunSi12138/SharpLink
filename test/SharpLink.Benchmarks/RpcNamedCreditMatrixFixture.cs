using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

[assembly: RpcCodec(typeof(SharpLink.Benchmarks.MatrixCreditItem), typeof(SharpLink.Benchmarks.MatrixCreditCodec))]

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcNamedCreditMatrix : IService
{
    [NonCancellable]
    ValueTask<int> UploadAsync(int items, IAsyncEnumerable<MatrixCreditItem> input);

    [NonCancellable]
    ValueTask<int> SendAsync(int items, IAsyncEnumerable<MatrixCreditItem> left,
        IAsyncEnumerable<MatrixCreditItem> right);
}

public readonly record struct MatrixCreditItem(int Number);

[RpcCodecSemanticIdentity(0x5250434D41545249UL, 0x5843524544495434UL)]
public sealed class MatrixCreditCodec : IRpcCodec<MatrixCreditItem>, IRpcSizedCodec<MatrixCreditItem>
{
    public bool CanExactSize => true;

    public bool TryGetEncodedSize(in MatrixCreditItem item, out int size)
    {
        size = sizeof(int);
        return true;
    }

    public bool TryGetEncodedSize(in MatrixCreditItem item, out int size, out IRpcSizedCodecSnapshot? snapshot)
    {
        snapshot = null;
        return TryGetEncodedSize(in item, out size);
    }

    public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
    {
        if (snapshot is not null)
            throw new InvalidOperationException("This fixed-width codec must not acquire a sizing snapshot.");
    }

    public void Serialize(in MatrixCreditItem item, IBufferWriter<byte> output) =>
        throw new InvalidOperationException("This workload requires the sized codec path.");

    public void SerializeSized(in MatrixCreditItem item, IBufferWriter<byte> output, int size,
        IRpcSizedCodecSnapshot? snapshot)
    {
        if (size != sizeof(int) || snapshot is not null)
            throw new InvalidOperationException("Expected a sized four-byte item.");
        BinaryPrimitives.WriteInt32LittleEndian(output.GetSpan(sizeof(int)), item.Number);
        output.Advance(sizeof(int));
    }

    public MatrixCreditItem Deserialize(in ReadOnlySequence<byte> input)
    {
        if (input.Length != sizeof(int))
            throw new InvalidOperationException("Unexpected encoded item length.");
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        input.CopyTo(bytes);
        return new(BinaryPrimitives.ReadInt32LittleEndian(bytes));
    }
}

[RpcService]
public sealed class RpcNamedCreditMatrixService : IRpcNamedCreditMatrix
{
    private TaskCompletionSource? _hold;
    private long _completed;

    internal long Completed => Interlocked.Read(ref _completed);
    internal void HoldReaders() => Volatile.Write(ref _hold, new(TaskCreationOptions.RunContinuationsAsynchronously));
    internal void ReleaseReaders() =>
        (Interlocked.Exchange(ref _hold, null) ?? throw new InvalidOperationException("Reader hold wasn't armed."))
        .SetResult();

    internal void ReleaseReadersIfHeld() => Interlocked.Exchange(ref _hold, null)?.TrySetResult();

    public async ValueTask<int> UploadAsync(int items, IAsyncEnumerable<MatrixCreditItem> input)
    {
        await ReadAsync(input, items, 0, Volatile.Read(ref _hold)?.Task).ConfigureAwait(false);
        Interlocked.Increment(ref _completed);
        return items;
    }

    public async ValueTask<int> SendAsync(int items, IAsyncEnumerable<MatrixCreditItem> left,
        IAsyncEnumerable<MatrixCreditItem> right)
    {
        var gate = Volatile.Read(ref _hold)?.Task;
        var leftRead = ReadAsync(left, items, 0, gate);
        var rightRead = ReadAsync(right, items, RpcNamedCreditMatrixFixture.RightOffset, gate);
        try { await leftRead.ConfigureAwait(false); }
        finally { await rightRead.ConfigureAwait(false); }
        Interlocked.Increment(ref _completed);
        return 2 * items;
    }

    private static async Task ReadAsync(IAsyncEnumerable<MatrixCreditItem> stream, int expected, int offset, Task? gate)
    {
        if (gate is not null)
            await gate.ConfigureAwait(false);
        var count = 0;
        await foreach (var item in stream.ConfigureAwait(false))
        {
            if (item.Number != offset + count++)
                throw new InvalidOperationException("Named stream order or identity did not match.");
        }
        if (count != expected)
            throw new InvalidOperationException("Named stream item count did not match.");
    }
}

internal static class RpcNamedCreditMatrixFixture
{
    internal const int RightOffset = 100_000;
    internal const int Credit = 512;
    internal const int ConnectionCredit = 16 * 1024 * 1024;

    internal static void Configure(SharpLinkRuntimeOptions options)
    {
        options.FlowControl.StreamReceiveWindowBytes = Credit;
        options.FlowControl.ConnectionReceiveWindowBytes = ConnectionCredit;
    }

    internal static StreamFlowController ResolveFlow(RpcSession session)
    {
        if (!session.IsPlainTcp || session.CompressionProfile is not null ||
            session.NegotiatedOptions?.StreamReceiveWindowBytes != Credit ||
            session.NegotiatedOptions.ConnectionReceiveWindowBytes != ConnectionCredit || !session.HasStreamFlowControl)
            throw new InvalidOperationException("The original connection did not negotiate the requested credit.");
        // Like M01, capture existing internal owners once, before measurement; no product hooks.
        return (typeof(RpcSession).GetField("_protocolState", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(session) as RpcSessionProtocolState)?.FlowController ??
            throw new InvalidOperationException("Cannot resolve the negotiated flow controller.");
    }

    // Mirrors the existing DirectionalCreditIntegrationTests witness, outside both measurement modes.
    internal static void RequireInputsWaiting(StreamFlowController flow, bool single)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = (Lock)typeof(StreamFlowController).GetField("_gate", fields)!.GetValue(flow)!;
        using var hold = gate.EnterScope();
        var queue = typeof(StreamFlowController).GetField("_waiters", fields)!.GetValue(flow)!;
        var owner = queue.GetType().GetProperty("First")!.GetValue(queue);
        long request = 0;
        var directions = 0;
        while (owner is not null)
        {
            var ownerType = owner.GetType();
            var key = ownerType.GetProperty("Key")!.GetValue(owner)!;
            var keyType = key.GetType();
            var current = (long)keyType.GetProperty("RequestId")!.GetValue(key)!;
            var direction = (ushort)keyType.GetProperty("StreamId")!.GetValue(key)!;
            if (ownerType.Name != "SizedCreditWaiter" || current == 0 ||
                (request != 0 && request != current) || direction is not (1 or 2) ||
                (directions & (1 << direction)) != 0)
                throw new InvalidOperationException("Peer credit waits are not for independent named directions.");
            request = current;
            directions |= 1 << direction;
            owner = ownerType.GetField("Next")!.GetValue(owner);
        }
        if (directions != (single ? 0b010 : 0b110))
            throw new InvalidOperationException("Unexpected input credit waiter directions.");
    }

    internal sealed class Source(int count, int offset) : IAsyncEnumerable<MatrixCreditItem>
    {
        public IAsyncEnumerator<MatrixCreditItem> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(count, offset, cancellationToken);

        private sealed class Enumerator(int count, int offset, CancellationToken token)
            : IAsyncEnumerator<MatrixCreditItem>
        {
            private int _index = -1;
            public MatrixCreditItem Current => new(offset + _index);
            public ValueTask<bool> MoveNextAsync()
            {
                token.ThrowIfCancellationRequested();
                return new(++_index < count);
            }
            public ValueTask DisposeAsync() => default;
        }
    }
}
