using System.Buffers;
using System.Text;
using SharpLink.Sdk;
using SharpLink.Serializer.SharpPack;
using SharpPack;

namespace SharpLink.PayloadBenchmarks;

[RpcContract]
public interface IPayloadRpc : IService
{
    [NonCancellable] ValueTask<int> EchoIntAsync(int value);
    [NonCancellable] ValueTask<string> EchoTextAsync(string value);
    [NonCancellable] ValueTask<byte[]> EchoBytesAsync(byte[] value);
    [NonCancellable] ValueTask<List<int>> EchoListAsync(List<int> value);
    [NonCancellable] ValueTask<Order> EchoOrderAsync(Order value);
}

[RpcService]
public sealed class PayloadService : IPayloadRpc
{
    public ValueTask<int> EchoIntAsync(int value) => new(value);
    public ValueTask<string> EchoTextAsync(string value) => new(value);
    public ValueTask<byte[]> EchoBytesAsync(byte[] value) => new(value);
    public ValueTask<List<int>> EchoListAsync(List<int> value) => new(value);
    public ValueTask<Order> EchoOrderAsync(Order value) => new(value);
}

[SharpPackable]
public partial class Order
{
    public int Id { get; set; }
    public string Customer { get; set; } = "";
    public List<OrderLine> Lines { get; set; } = [];
    public Dictionary<string, string> Labels { get; set; } = [];
    public byte[] Attachment { get; set; } = [];
}

[SharpPackable]
public partial class OrderLine
{
    public string Name { get; set; } = "";
    public int[] Quantities { get; set; } = [];
    public int? Discount { get; set; }
}

internal static class Payloads
{
    internal static List<Scenario> Create()
    {
        var cases = new List<Scenario>();
        Add("int", 42, sizeof(int), static (rpc, x) => rpc.EchoIntAsync(x), static (x, y) => x == y);
        foreach (int kib in new[] { 8, 64, 256, 1024 })
        {
            int size = kib * 1024;
            Add($"list-{kib}k", Enumerable.Range(0, size / sizeof(int)).Select(i => i % 64).ToList(), size,
                static (rpc, x) => rpc.EchoListAsync(x), static (x, y) => x.SequenceEqual(y));
            Add($"order-{kib}k", CreateOrder(kib), size, static (rpc, x) => rpc.EchoOrderAsync(x), SameOrder);
            string unicode = string.Concat(Enumerable.Repeat("汉🙂!", size / 8));
            if (Encoding.UTF8.GetByteCount(unicode) != size)
                throw new InvalidDataException("Unexpected UTF-8 fixture length.");
            Add($"ascii-{kib}k", new string('a', size), size,
                static (rpc, x) => rpc.EchoTextAsync(x), static (x, y) => x == y);
            Add($"unicode-{kib}k", unicode, size,
                static (rpc, x) => rpc.EchoTextAsync(x), static (x, y) => x == y);
            byte[] bytes = Pattern(size);
            Add($"bytes-{kib}k", bytes, size,
                static (rpc, x) => rpc.EchoBytesAsync(x), static (x, y) => x.AsSpan().SequenceEqual(y));
            var noise = new byte[size];
            new Random(7301).NextBytes(noise);
            Add($"random-{kib}k", noise, size,
                static (rpc, x) => rpc.EchoBytesAsync(x), static (x, y) => x.AsSpan().SequenceEqual(y));
            foreach (var transport in new[] { "sharedmemory", "namedpipe", "sharedmemory-64k" })
                cases.Add(new($"transport/{transport}/bytes-{kib}k", size,
                    run => Transport.MeasureAsync(run, transport, bytes)));
        }
        return cases;

        void Add<T>(string name, T input, int size, Func<IPayloadRpc, T, ValueTask<T>> echo,
            Func<T, T, bool> equals) where T : notnull
        {
            var codec = SharpPackRpcCodec.Create<T>(new SharpPackSerializerContext());
            var writer = new ArrayBufferWriter<byte>();
            codec.Serialize(input, writer);
            byte[] expected = writer.WrittenSpan.ToArray();
            var sequence = new ReadOnlySequence<byte>(expected);
            bool Valid(T? value) => value is not null && equals(input, value);
            if (!Valid(codec.Deserialize(sequence)))
                throw new InvalidDataException($"SharpPack round trip failed for {name}.");

            if (input is Order && expected.Length != size)
                throw new InvalidDataException($"Unexpected SharpPack size for {name}.");
            cases.Add(new($"sharppack/encode/{name}", size, run => run.MeasureAsync(() =>
            {
                writer.ResetWrittenCount();
                codec.Serialize(input, writer);
                return ValueTask.FromResult(writer.WrittenMemory);
            }, actual => actual.Span.SequenceEqual(expected)), expected.Length));
            cases.Add(new($"sharppack/decode/{name}", size, run => run.MeasureAsync(
                () => ValueTask.FromResult(codec.Deserialize(sequence)), Valid), expected.Length));

            foreach (string transport in new[] { "tcp", "sharedmemory", "namedpipe" })
            foreach (bool compress in new[] { false, true })
            {
                string policy = compress ? "zstd" : "off";
                cases.Add(new($"rpc/{transport}/{policy}/{name}", size,
                    run => Rpc.MeasureAsync(run, transport, compress, name, rpc => echo(rpc, input), Valid)));
            }
        }
    }

    // Same 16-byte cycle as RpcAdmissionCompressionFeatureRunner's 8192-byte request.
    private static byte[] Pattern(int size)
        => Enumerable.Range(0, size).Select(i => (byte)(i & 15)).ToArray();

    private static Order CreateOrder(int kib)
    {
        var order = new Order
        {
            Id = 37,
            Customer = "客户-42",
            Lines = Enumerable.Range(0, 8 * kib).Select(i => new OrderLine
            {
                Name = $"item-商品-{i:D4}",
                Quantities = [i, -i, 4, 9],
                Discount = i % 2 == 0 ? null : i
            }).ToList(),
            Labels = new() { ["region"] = "香港", ["channel"] = "retail" }
        };
        var writer = new ArrayBufferWriter<byte>();
        SharpPackRpcCodec.Create<Order>(new SharpPackSerializerContext()).Serialize(order, writer);
        order.Attachment = Pattern(kib * 1024 - writer.WrittenCount);
        return order;
    }

    private static bool SameOrder(Order x, Order y)
    {
        if (x.Id != y.Id || x.Customer != y.Customer || x.Lines.Count != y.Lines.Count ||
            x.Labels.Count != y.Labels.Count || !x.Attachment.AsSpan().SequenceEqual(y.Attachment))
            return false;
        foreach (var (key, value) in x.Labels)
            if (!y.Labels.TryGetValue(key, out var other) || other != value)
                return false;
        for (int i = 0; i < x.Lines.Count; i++)
        {
            var left = x.Lines[i];
            var right = y.Lines[i];
            if (left.Name != right.Name || left.Discount != right.Discount ||
                !left.Quantities.AsSpan().SequenceEqual(right.Quantities))
                return false;
        }
        return true;
    }
}
