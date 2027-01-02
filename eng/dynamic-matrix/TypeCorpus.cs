using System.Buffers;
using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using SharpLink.Runtime;
using SharpLink.Schema;
using JsonWire = SharpLink.Schema.StreamingJsonSharpPackTranscoder;

[RpcContract, SharpLinkDiscoverable]
public interface ICatalog : IService
{
    ValueTask<Catalog> EchoAsync(Catalog value, CancellationToken token);
}

public struct Listing
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public string? Label { get; set; }
}

public sealed class Catalog
{
    [RpcMember(1)] public Dictionary<string, Dictionary<string, Listing?>?> Stores { get; set; } = [];
    [RpcMember(2)] public Guid Id { get; set; }
    [RpcMember(3)] public PortableUuid Uuid { get; set; }
    [RpcMember(4)] public DateTime Stamp { get; set; }
    [RpcMember(5)] public ImmutableArray<int>? Counts { get; set; }
}

[RpcService]
public sealed class CatalogService : ICatalog
{
    public int Calls;

    public ValueTask<Catalog> EchoAsync(Catalog value, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(value);
    }
}

internal static partial class Matrix
{
    private static async Task<object> TypeHost(string pipe, CancellationToken ct)
    {
        await using var host = Host(pipe);
        var service = new CatalogService();
        await using var handle = await host.CreateServiceAsync<ICatalog>(service, Expose.On("in").RequireScope("read"), ct);
        await host.StartAsync(ct);
        Console.WriteLine("ready");
        Check(await Console.In.ReadLineAsync(ct) == "done", "Missing corpus.");
        Check(service.Calls == 32, $"Unexpected corpus dispatch count: {service.Calls}.");
        return new { service.Calls };
    }

    private static async Task<object> TypeCorpus(PeerSession peer, CancellationToken ct)
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var owner = typeof(ICatalog).Assembly;
        var codec = RpcGeneratedCodecResolver.GetProvider(runtime, owner).GetCodec<Catalog>();
        Check(codec.GetType().Assembly == owner, "Missing generated Catalog codec.");
        var proxy = peer.GetProxy<ICatalog>();
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(ICatalog), ct);
        var schema = view.Schema;
        using var emit = new SharpLinkEmitClient(view);
        var clr = emit.BindMethod(nameof(ICatalog.EchoAsync));
        var json = view.BindMethod(nameof(ICatalog.EchoAsync));
        Check(clr.Backend == DynamicBackend.Emit && json.Backend == DynamicBackend.Interpreted, "Wrong corpus backend.");
        int root = clr.Schema.ResponseTypeIndex;
        var compiled = emit.GetCodec(root);
        var layouts = Enumerable.Range(0, schema.Types.Count).Select(i => WireShape.Get(schema, i).LayoutId).Order().ToArray();
        var rows = new Dictionary<string, object>();
        var id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        (string Name, ImmutableArray<int>? Value, object? Json)[] arrays =
        [
            ("absent", null, null),
            ("default", default(ImmutableArray<int>), new Dictionary<string, bool> { ["$default"] = true }),
            ("empty", ImmutableArray<int>.Empty, Array.Empty<int>()),
            ("items", ImmutableArray.Create(int.MinValue, 0, int.MaxValue), new[] { int.MinValue, 0, int.MaxValue })
        ];
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
        foreach (var (name, counts, projection) in arrays)
        {
            var key = $"{kind}/{name}";
            var value = new Catalog
            {
                Stores =
                {
                    [""] = null, ["empty"] = [],
                    ["茶"] = new()
                    {
                        [""] = null, ["a"] = new Listing { Label = "茶" },
                        ["A"] = new Listing { Stock = 0 }, ["z"] = new Listing { Stock = 7, Label = "" }
                    }
                },
                Id = id, Uuid = new(id), Stamp = new(DateTime.UnixEpoch.Ticks + 7, kind), Counts = counts
            };
            var expected = Write(codec, value);
            var typed = Write(codec, await proxy.EchoAsync(value, ct));
            Check(expected.AsSpan().SequenceEqual(typed), $"Static echo mismatch at {key}.");

            // Pass an actual static response through the plan's reader, constructor and RPC writer.
            var input = compiled.Deserialize(new ReadOnlySequence<byte>(typed));
            var output = (ITuple)(await clr.InvokeAsync(clr.CreateArguments(input), ct))!;
            var emitted = Write(compiled, (object?)output);
            var stores = (IDictionary)output[0]!;
            var products = (IDictionary)stores["茶"]!;
            Check(stores.Count == 3 && stores.Contains("") && stores[""] is null &&
                stores["empty"] is IDictionary { Count: 0 } && products.Count == 4 &&
                products.Contains("") && products[""] is null &&
                products["a"] is ITuple a && a[0] is null && (string?)a[1] == "茶" &&
                products["A"] is ITuple b && Equals(b[0], 0) && b[1] is null &&
                products["z"] is ITuple z && Equals(z[0], 7) && (string?)z[1] == "" &&
                Equals(output[1], id) && Equals(output[2], value.Uuid) &&
                output[3] is DateTime stamp && stamp.Kind == kind && stamp.Ticks == value.Stamp.Ticks &&
                Matches(counts, output[4]) && emitted.AsSpan().SequenceEqual(typed), $"Emit mismatch at {key}.");

            var item = new { value.Stores, value.Id, Uuid = id, value.Stamp, Counts = projection };
            var args = JsonSerializer.SerializeToUtf8Bytes(new[] { item });
            string interpreted;
            if (kind == DateTimeKind.Local)
            {
                // The UTF-8 adapter deliberately has no timezone-dependent Local representation.
                await ExpectCode(json.InvokeUtf8Async(args, ct).AsTask(), SharpLinkErrorCode.InvalidArgument);
                using var writer = new Utf8JsonWriter(Stream.Null);
                try
                {
                    JsonWire.TranscodeBinaryToJson(emitted, schema, root, writer);
                    throw new InvalidDataException("Interpreter accepted Local ticks.");
                }
                catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.ProtocolViolation)
                {
                    interpreted = "InvalidArgument/ProtocolViolation";
                }
            }
            else
            {
                var reply = await json.InvokeUtf8Async(args, ct);
                var bytes = new ArrayBufferWriter<byte>();
                JsonWire.TranscodeJsonToBinary(reply, schema, root, bytes);
                var fromEmit = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(fromEmit))
                    JsonWire.TranscodeBinaryToJson(emitted, schema, root, writer);
                var expectedJson = JsonSerializer.SerializeToElement(item);
                Check(JsonElement.DeepEquals(expectedJson, JsonSerializer.Deserialize<JsonElement>(reply)) &&
                    JsonElement.DeepEquals(expectedJson, JsonSerializer.Deserialize<JsonElement>(fromEmit.WrittenSpan)) &&
                    bytes.WrittenSpan.SequenceEqual(typed), $"Interpreted mismatch at {key}.");
                var decoded = compiled.Deserialize(new ReadOnlySequence<byte>(bytes.WrittenMemory));
                Check(Write(compiled, decoded).AsSpan().SequenceEqual(typed), $"Interpreter to Emit mismatch at {key}.");
                interpreted = Convert.ToHexString(bytes.WrittenSpan);
            }
            rows.Add(key, new { @static = Convert.ToHexString(typed), emit = Convert.ToHexString(emitted), interpreted });
        }
        return new { layouts, rows };

        static bool Matches(ImmutableArray<int>? expected, object? actual)
        {
            if (!expected.HasValue) return actual is null;
            if (actual is not EmitImmutableArray array) return false;
            return expected.Value.IsDefault ? array.Items is null :
                array.Items is int[] items && expected.Value.AsSpan().SequenceEqual(items);
        }

        static byte[] Write<T>(IRpcCodec<T> codec, T value)
        {
            using var buffer = new PooledByteBufferWriter();
            codec.Serialize(value, buffer);
            return buffer.WrittenSpan.ToArray();
        }
    }
}
