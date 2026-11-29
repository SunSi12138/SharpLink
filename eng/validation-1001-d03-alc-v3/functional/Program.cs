using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

using var context = new SharpLinkRuntimeContextBuilder().Build();
var codec = context.Codecs.GetCodec<ImmutableArray<DecodeItem>>();
if (codec.GetType().Assembly != typeof(DecodeItem).Assembly)
    throw new InvalidOperationException("Expected the actual generated managed ImmutableArray codec.");

if (args is ["emit", var emitDirectory])
{
    Directory.CreateDirectory(emitDirectory);
    foreach (var profile in Fixture.Profiles)
    {
        using var writer = new PooledByteBufferWriter();
        codec.Serialize(Fixture.MakeItems(profile.Count), writer);
        File.WriteAllBytes(Path.Combine(emitDirectory, profile.Name + ".bin"), writer.WrittenSpan.ToArray());
    }
    return;
}

if (args is ["check", var checkDirectory])
{
    foreach (var profile in Fixture.Profiles)
    {
        var bytes = Fixture.Load(checkDirectory, profile);
        Fixture.Validate(profile, codec.Deserialize(Fixture.MakeSequence(bytes, profile.Segmented)));
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        runtime = RuntimeInformation.FrameworkDescription,
        os = RuntimeInformation.OSDescription,
        architecture = RuntimeInformation.ProcessArchitecture.ToString(),
        gcServer = GCSettings.IsServerGC,
        gcLatencyMode = GCSettings.LatencyMode.ToString(),
        threading = Environment.ProcessorCount,
        codec = codec.GetType().FullName
    }));
    return;
}

throw new ArgumentException("Only functional emit/check commands are supported.");

internal static class Fixture
{
    private static object? s_sink;

    internal static readonly Profile[] Profiles =
    [
        new("empty", 0, false),
        new("managed8", 8, false),
        new("managed128-segmented", 128, true)
    ];

    internal static byte[] Load(string directory, Profile profile) =>
        File.ReadAllBytes(Path.Combine(directory, profile.Name + ".bin"));

    internal static ImmutableArray<DecodeItem> MakeItems(int count)
    {
        var items = ImmutableArray.CreateBuilder<DecodeItem>(count);
        for (var i = 0; i < count; i++)
            items.Add(new DecodeItem { Value = i * 19 + 3, Text = Text(i) });
        return items.MoveToImmutable();
    }

    internal static void Validate(Profile profile, ImmutableArray<DecodeItem> values)
    {
        if (values.IsDefault || values.Length != profile.Count ||
            (profile.Count == 0 && values != ImmutableArray<DecodeItem>.Empty))
            throw new InvalidOperationException("Incorrect collection length or empty/default semantics.");
        for (var i = 0; i < values.Length; i++)
            if (values[i].Value != i * 19 + 3 || values[i].Text != Text(i))
                throw new InvalidOperationException("Incorrect decoded item.");
    }

    internal static ReadOnlySequence<byte> MakeSequence(byte[] bytes, bool segmented)
    {
        if (!segmented)
            return new(bytes);
        const int stride = 113;
        var head = new Segment(bytes.AsMemory(0, Math.Min(stride, bytes.Length)));
        var tail = head;
        for (var i = stride; i < bytes.Length; i += stride)
            tail = tail.Append(bytes.AsMemory(i, Math.Min(stride, bytes.Length - i)));
        if (ReferenceEquals(head, tail))
            throw new InvalidOperationException("Segmented fixture must span more than one segment.");
        return new(head, 0, tail, tail.Memory.Length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long Decode(
        IRpcCodec<ImmutableArray<DecodeItem>> codec,
        in ReadOnlySequence<byte> payload,
        int iterations,
        bool inject)
    {
        var checksum = 0L;
        for (var i = 0; i < iterations; i++)
        {
            checksum += Stamp(codec.Deserialize(payload));
            if (inject)
                Volatile.Write(ref s_sink, new byte[128]);
        }
        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static long ArrayControl(int length, int iterations)
    {
        var checksum = 0L;
        for (var i = 0; i < iterations; i++)
        {
            var storage = new DecodeItem[length];
            Volatile.Write(ref s_sink, storage);
            checksum += storage.Length;
        }
        return checksum;
    }

    internal static int Stamp(ImmutableArray<DecodeItem> values) =>
        values.IsEmpty ? 17 : values.Length + values[0].Text.Length + values[^1].Value;

    private static string Text(int i) => "D03 漢🙂 value " + i.ToString(CultureInfo.InvariantCulture);

    internal readonly record struct Profile(string Name, int Count, bool Segmented);

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}

[RpcSerializable]
public sealed class DecodeEnvelope
{
    [RpcMember(1)] public ImmutableArray<DecodeItem> Items { get; set; }
}

[RpcSerializable]
public sealed class DecodeItem
{
    [RpcMember(1)] public int Value { get; set; }
    [RpcMember(2)] public string Text { get; set; } = string.Empty;
}
