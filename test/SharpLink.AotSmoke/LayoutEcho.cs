using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Serializer.SharpPack;

namespace SharpLink.AotSmoke;

// Request closed, statically reachable factories from the real SDK generator.
[RpcContract]
public interface ILayoutEchoCodecs : IService
{
    [NonCancellable] ValueTask<ImmutableArray<int>?> OptionalAsync();
    [NonCancellable] ValueTask<string?[]> StringsAsync();
    [NonCancellable] ValueTask<List<string?>> ListAsync();
    [NonCancellable] ValueTask<Memory<string?>> MemoryAsync();
    [NonCancellable] ValueTask<ReadOnlyMemory<string?>> ViewAsync();
    [NonCancellable] ValueTask<ImmutableArray<string?>> ImmutableAsync();
    [NonCancellable] ValueTask<int[][]> NestedAsync();
    [NonCancellable] ValueTask<Dictionary<string, int[]>> MapAsync();
}

internal static class LayoutEcho
{
    private enum Rank { Minimum = int.MinValue, Maximum = int.MaxValue }

    internal static int Run()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var codecs = RpcGeneratedCodecResolver.GetProvider(runtime, typeof(ILayoutEchoCodecs).Assembly);
        var aligned = SharpPackRpcCodec.Create<int?>(new());
        var builtin = codecs.GetCodec<int?>();
        var generated = codecs.GetCodec<ImmutableArray<int>?>();
        var rank = codecs.GetCodec<Rank>();
        var id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        var utc = new DateTime(1, DateTimeKind.Utc);
        if (generated.GetType().Assembly != typeof(ILayoutEchoCodecs).Assembly)
            throw new InvalidDataException("Missing generated nullable codec.");

        Console.WriteLine(CodecVectorChecks.EnvironmentTag);
        while (Console.ReadLine() is { } line)
        {
            var parts = line.Split(' ');
            string name = parts[0];
            byte[] input = Convert.FromHexString(parts[1]);
            byte[] output = name switch
            {
                "aligned" => Echo(aligned, (int?)7),
                "aligned-null" => Echo(aligned, null),
                "fixed" => Echo(builtin, (int?)7),
                "fixed-null" => Echo(builtin, null),
                "optional-absent" => Echo(generated, null),
                "optional-default" => Echo(generated, (ImmutableArray<int>?)default(ImmutableArray<int>)),
                "optional-empty" => Echo(generated, (ImmutableArray<int>?)ImmutableArray<int>.Empty),
                "optional-value" => Echo(generated, (ImmutableArray<int>?)ImmutableArray.Create(7)),
                "uuid" => Echo(codecs.GetCodec<PortableUuid>(), new PortableUuid(id)),
                "guid" => Echo(codecs.GetCodec<Guid>(), id),
                "timestamp" => Echo(codecs.GetCodec<PortableTimestamp>(), new PortableTimestamp(utc)),
                "datetime" => Echo(codecs.GetCodec<DateTime>(), utc),
                "minimum" => Echo(rank, Rank.Minimum),
                "maximum" => Echo(rank, Rank.Maximum),
                "utf8" => Echo(SharpPackRpcCodec.Create<string>(new()), "A茶🍎"),
                "utf16" => Echo(codecs.GetCodec<string>(), "A茶🍎"),
                "strings" => EchoStrings(["", null, "A"]),
                "strings-empty" => EchoStrings([]),
                "nested" => Echo(codecs.GetCodec<int[][]>(), new int[][] { [], [int.MinValue, int.MaxValue] }),
                "bytes-empty" => Echo(codecs.GetCodec<byte[]>(), Array.Empty<byte>()),
                "bytes" => Echo(codecs.GetCodec<byte[]>(), new byte[] { 0, 255, 16 }),
                "packed-map" => Echo(SharpPackRpcCodec.Create<Dictionary<string, string>>(new()),
                    new Dictionary<string, string> { ["K"] = "", ["k"] = "茶" }),
                "framed-map" => Echo(codecs.GetCodec<Dictionary<string, int[]>>(),
                    new Dictionary<string, int[]> { ["z"] = [7], ["a"] = [] }),
                _ => throw new InvalidDataException($"Unknown layout fixture {name}.")
            };
            Console.WriteLine($"{name} {Convert.ToHexString(output)}");

            byte[] Echo<T>(IRpcCodec<T> codec, T value) => CodecVectorChecks.RoundTrip(name, codec, value, input);

            // These CLR projections share the same count and per-item framing.
            byte[] EchoStrings(string?[] values)
            {
                Echo(codecs.GetCodec<List<string?>>(), new List<string?>(values));
                Echo(codecs.GetCodec<Memory<string?>>(), values.AsMemory());
                Echo(codecs.GetCodec<ReadOnlyMemory<string?>>(), new ReadOnlyMemory<string?>(values));
                Echo(codecs.GetCodec<ImmutableArray<string?>>(), ImmutableArray.CreateRange(values));
                return Echo(codecs.GetCodec<string?[]>(), values);
            }
        }
        return 0;
    }
}
