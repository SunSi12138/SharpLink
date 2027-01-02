using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Schema;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

// An async iterator by itself can start the same RPC on a second enumeration.
internal sealed class SingleReader<T>(IAsyncEnumerable<T> source, DynamicExecutionPlan? owner = null) : IAsyncEnumerable<T>
{
    private IAsyncEnumerable<T>? _source = source;
    private DynamicExecutionPlan? _owner = owner;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        var output = Interlocked.Exchange(ref _source, null)
            ?? throw new InvalidOperationException("An RPC output stream permits one reader.");
        var plan = _owner;
        _owner = null;
        var reader = output.GetAsyncEnumerator(cancellationToken);
        return plan is null ? reader : new PlanReader(reader, plan);
    }

    // Claiming an enumerator does not admit an RPC. Check at first MoveNext,
    // then let an admitted reader finish even when its plan is disposed.
    private sealed class PlanReader(IAsyncEnumerator<T> reader, DynamicExecutionPlan plan) : IAsyncEnumerator<T>
    {
        private DynamicExecutionPlan? _pending = plan;
        public T Current => reader.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            _pending?.Check();
            _pending = null;
            return reader.MoveNextAsync();
        }

        public ValueTask DisposeAsync() => reader.DisposeAsync();
    }
}

internal interface IStreamLifetime
{
    void Retain();
    void Release();

    static bool TransferTo<T>(IAsyncEnumerator<T> reader, IStreamLifetime lease)
    {
        if (reader is not Client.IPhysicalOutput output) return false;
        output.OnReleased(lease.Release);
        return true;
    }
}

// A local representation can use null for a non-null wire value, such as
// default(ImmutableArray<T>). Message hooks see that same local representation.
internal interface IStreamItemProjection
{
    bool AllowsNull { get; }
}

// Both providers snapshot by ordinal name, then dispatch by declared stream slot.
// Only the native sink pulls items and owns transport credit, cancellation and EOF.
internal readonly struct NativeStreams<T> : IRpcClientStreamWriter
{
    private readonly record struct Input(IAsyncEnumerable<T> Source, IRpcCodec<T> Codec, bool Nullable);
    private readonly Input[] _items;
    private readonly IStreamLifetime? _lifetime;

    private NativeStreams(Input[] items, IStreamLifetime? lifetime) => (_items, _lifetime) = (items, lifetime);

    internal static NativeStreams<T> Bind(SchemaMethodDescriptor method,
        IReadOnlyDictionary<string, IAsyncEnumerable<T>> streams, IRpcCodec<T>[] codecs, IStreamLifetime? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var fields = method.Streams!;
        if (streams.Count != fields.Count) throw Invalid();
        var named = new Dictionary<string, IAsyncEnumerable<T>>(StringComparer.Ordinal);
        foreach (var (name, source) in streams)
            if (name is null || source is null || named.Count >= fields.Count || !named.TryAdd(name, source))
                throw Invalid();

        var items = new Input[fields.Count];
        foreach (var field in fields)
        {
            if (!named.TryGetValue(field.Name, out var source)) throw Invalid();
            var codec = codecs[field.Slot];
            items[field.Slot] = new(source, codec, codec is IStreamItemProjection projection
                ? projection.AllowsNull : field.IsNullable);
        }
        return new(items, lifetime);

        SharpLinkException Invalid() => new(SharpLinkErrorCode.InvalidArgument,
            $"Method '{method.Name}' requires exactly one source for each declared input stream.");
    }

    public async ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
    {
        _lifetime?.Retain();
        try
        {
            if (_items.Length == 1)
            {
                await sink.SendClientStreamAsync(requestId, 1, _items[0].Source, _items[0].Codec,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var uploads = new Task[_items.Length];
            for (var i = 0; i < _items.Length; i++) uploads[i] = Upload(_items[i], checked((ushort)(i + 1)));
            await Task.WhenAll(uploads).ConfigureAwait(false);

            async Task Upload(Input input, ushort id)
            {
                try
                {
                    await sink.SendClientStreamAsync(requestId, id, input.Source, input.Codec, stop.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    throw;
                }
            }
        }
        finally { _lifetime?.Release(); }
    }

    public TWriter WithRequestInterceptors<TWriter>(RpcGeneratedUnaryInterceptors interceptors,
        SharpLinkUnaryCallContext context) where TWriter : struct, IRpcClientStreamWriter
    {
        if (typeof(TWriter) != typeof(NativeStreams<T>))
            throw new InvalidOperationException("Incompatible dynamic stream writer.");
        var wrapped = new Input[_items.Length];
        for (var i = 0; i < _items.Length; i++)
        {
            var item = _items[i];
            wrapped[i] = item with
            {
                Source = interceptors.InterceptRequestMessages(item.Source, context, item.Nullable)
            };
        }
        return (TWriter)(object)new NativeStreams<T>(wrapped, _lifetime);
    }
}
