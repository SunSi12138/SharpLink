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
    IAsyncEnumerable<MatrixCreditItem> DownloadAsync(int count);

    [NonCancellable]
    IAsyncEnumerable<MatrixCreditItem> ExchangeAsync(int inputCount, int outputCount,
        IAsyncEnumerable<MatrixCreditItem> input);

    [Oneway, NonCancellable]
    ValueTask PostAsync(int batch, int sequence, int count, IAsyncEnumerable<MatrixCreditItem> input);

    [NonCancellable]
    ValueTask<int> UploadAsync(int items, IAsyncEnumerable<MatrixCreditItem> input);

    [NonCancellable]
    ValueTask<int> SendAsync(int items, IAsyncEnumerable<MatrixCreditItem> left,
        IAsyncEnumerable<MatrixCreditItem> right);

    // Client-streaming requests need explicit opt-in to the configured timeout fallback.
    [SharpLink.Sdk.TimeoutAttribute]
    ValueTask<int> SendControlledAsync(int items, IAsyncEnumerable<MatrixCreditItem> left,
        IAsyncEnumerable<MatrixCreditItem> right, CancellationToken cancellationToken = default,
        SharpLinkCallContextValue context = default);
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

    public IAsyncEnumerable<MatrixCreditItem> DownloadAsync(int count) =>
        ProduceAsync(count, Task.CompletedTask);

    public IAsyncEnumerable<MatrixCreditItem> ExchangeAsync(int inputCount, int outputCount,
        IAsyncEnumerable<MatrixCreditItem> input) =>
        ProduceAsync(outputCount, ReadAsync(input, inputCount, 0, Volatile.Read(ref _hold)?.Task));

    private async IAsyncEnumerable<MatrixCreditItem> ProduceAsync(int count, Task input)
    {
        // Duplex consumes input concurrently; output EOF cannot precede the validated input EOF.
        try
        {
            for (var i = 0; i < count; i++)
                yield return new MatrixCreditItem(RpcNamedCreditMatrixFixture.RightOffset + i);
        }
        finally { await input.ConfigureAwait(false); }
        Interlocked.Increment(ref _completed);
    }

    private PostBatch? _posts;
    private int _invalid;

    internal sealed class PostBatch(int id, int count, int items)
    {
        internal readonly int Id = id;
        internal readonly int Items = items;
        internal readonly int[] Seen = new int[count];
        internal readonly TaskCompletionSource? Finish = id == -1
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        internal int Read;
        internal int Done;
    }

    internal void OpenPosts(int id, int count, int items) =>
        Volatile.Write(ref _posts, new PostBatch(id, count, items));

    internal int PostsRead => Volatile.Read(ref _posts!.Read);

    internal bool PostsDrained(bool held = false)
    {
        if (Volatile.Read(ref _invalid) != 0)
            throw new InvalidOperationException("Invalid stream OneWay post.");
        var posts = Volatile.Read(ref _posts)!;
        return Volatile.Read(ref posts.Read) == posts.Seen.Length &&
            Volatile.Read(ref posts.Done) == (held ? 0 : posts.Seen.Length);
    }

    internal void ReleasePost() => Volatile.Read(ref _posts)?.Finish?.TrySetResult();

    public async ValueTask PostAsync(int batch, int sequence, int count, IAsyncEnumerable<MatrixCreditItem> input)
    {
        try
        {
            var posts = Volatile.Read(ref _posts);
            if (posts is null || posts.Id != batch || posts.Items != count ||
                (uint)sequence >= (uint)posts.Seen.Length || Interlocked.Exchange(ref posts.Seen[sequence], 1) != 0)
                throw new InvalidOperationException("Stale, duplicate or unexpected stream OneWay post.");
            await ReadAsync(input, count, 0, Volatile.Read(ref _hold)?.Task).ConfigureAwait(false);
            Interlocked.Increment(ref posts.Read);
            if (posts.Finish is not null)
                await posts.Finish.Task.ConfigureAwait(false);
            Interlocked.Increment(ref _completed);
            Interlocked.Increment(ref posts.Done);
        }
        catch
        {
            Volatile.Write(ref _invalid, 1);
            throw;
        }
    }

    public async ValueTask<int> UploadAsync(int items, IAsyncEnumerable<MatrixCreditItem> input)
    {
        await ReadAsync(input, items, 0, Volatile.Read(ref _hold)?.Task).ConfigureAwait(false);
        Interlocked.Increment(ref _completed);
        return items;
    }

    internal RpcNamedControlFeatureRunner? Control { get; init; }

    public ValueTask<int> SendControlledAsync(int items, IAsyncEnumerable<MatrixCreditItem> left,
        IAsyncEnumerable<MatrixCreditItem> right, CancellationToken cancellationToken = default,
        SharpLinkCallContextValue context = default) =>
        (Control ?? throw new InvalidOperationException("Missing stream control profile."))
            .Invoke(this, items, left, right, cancellationToken, context);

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
    internal static long RequireWaiting(StreamFlowController flow, int mask) =>
        RequireWaiting(flow, mask, false, out _);

    internal static long RequireWaiting(StreamFlowController flow, int mask, bool allowUnpooled, out string ownerKind)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = (Lock)typeof(StreamFlowController).GetField("_gate", fields)!.GetValue(flow)!;
        using var hold = gate.EnterScope();
        var queue = typeof(StreamFlowController).GetField("_waiters", fields)!.GetValue(flow)!;
        var owner = queue.GetType().GetProperty("First")!.GetValue(queue);
        ownerKind = string.Empty;
        long request = 0;
        var directions = 0;
        while (owner is not null)
        {
            var ownerType = owner.GetType();
            var key = ownerType.GetProperty("Key")!.GetValue(owner)!;
            var keyType = key.GetType();
            var current = (long)keyType.GetProperty("RequestId")!.GetValue(key)!;
            var direction = (ushort)keyType.GetProperty("StreamId")!.GetValue(key)!;
            ownerKind = ownerType.Name;
            if ((ownerKind != "SizedCreditWaiter" && !(allowUnpooled && ownerKind == "CreditWaiter")) || current == 0 ||
                (request != 0 && request != current) || direction is not (0 or 1 or 2) ||
                (directions & (1 << direction)) != 0)
                throw new InvalidOperationException("Unexpected wire-credit owner, request or direction.");
            request = current;
            directions |= 1 << direction;
            owner = ownerType.GetField("Next")!.GetValue(owner);
        }
        if (directions != mask)
            throw new InvalidOperationException("Unexpected credit waiter directions.");
        return request;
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
