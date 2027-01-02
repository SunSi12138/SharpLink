namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private const string SharpPackCollectionBudgetSource = """
    internal static IRpcCodec<T> Bind<T>(IRpcCodec<T> codec) => new CompositeCodec<T>(codec);

    // SharpPack formatters are synchronous and do not accept a caller budget.
    // Save and restore it across re-entrant getters, writers and failed calls.
    // A raw SharpPack invocation outside an RPC codec has no active budget.
    [ThreadStatic] private static RpcGeneratedCollectionBudget? _current;

    private sealed class CompositeCodec<T>(IRpcCodec<T> inner) : IRpcGeneratedCompositeCodec<T>
    {
        public void Serialize(in T value, IBufferWriter<byte> writer)
        {
            var budget = new RpcGeneratedCollectionBudget();
            Serialize(value, writer, ref budget);
        }

        public T? Deserialize(in ReadOnlySequence<byte> buffer)
        {
            var budget = new RpcGeneratedCollectionBudget();
            return Deserialize(buffer, ref budget);
        }

        public void Serialize(in T value, IBufferWriter<byte> writer, ref RpcGeneratedCollectionBudget budget)
        {
            var previous = _current;
            _current = budget;
            try { inner.Serialize(value, writer); }
            finally
            {
                budget = _current.GetValueOrDefault();
                _current = previous;
            }
        }

        public T? Deserialize(in ReadOnlySequence<byte> buffer, ref RpcGeneratedCollectionBudget budget)
        {
            var previous = _current;
            _current = budget;
            try { return inner.Deserialize(buffer); }
            finally
            {
                budget = _current.GetValueOrDefault();
                _current = previous;
            }
        }
    }

    internal sealed class CollectionFormatter<T>(global::SharpPack.SharpPackFormatter<T> inner, Func<T, int> count)
        : global::SharpPack.SharpPackFormatter<T>
    {
        public override void Serialize<TBufferWriter>(ref global::SharpPack.SharpPackWriter<TBufferWriter> writer,
            scoped ref T? value)
        {
            if (value is not null && _current is { } budget)
            {
                budget.Charge(count(value));
                _current = budget;
            }
            inner.Serialize(ref writer, ref value);
        }

        public override void Deserialize(ref global::SharpPack.SharpPackReader reader, scoped ref T? value)
        {
            if (_current is { } budget && reader.TryPeekCollectionHeader(out var length))
            {
                // An invalid wire count is distinct from valid siblings exhausting the root.
                if ((uint)length > RpcGeneratedCodecWire.MaximumCollectionItems)
                    throw RpcGeneratedCodecWire.DataLoss("Invalid collection count.");
                budget.Charge(length);
                _current = budget;
            }
            inner.Deserialize(ref reader, ref value);
        }
    }
""";
}
