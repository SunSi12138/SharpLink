using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using SharpLink.Abstractions;
using SharpLink.Runtime;

public static class ExactProbe
{
    // The BCL delegate/tuple contract crosses the private ALC. Result DTOs, runtime
    // context, codec, and all decode work stay in the exact manifest owner's ALC.
    public static (Func<int, int, int, bool, (long WallTicks, long ThreadCpuNs, int Ops, long Checksum, int Gen0)> Run,
        string[] Identity, IDisposable Context) Boot(string wireDirectory)
    {
        var owner = typeof(DecodeItem).Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(owner);
        if (alc is null || alc == AssemblyLoadContext.Default ||
            AssemblyLoadContext.GetLoadContext(typeof(SharpLinkRuntimeContext).Assembly) != AssemblyLoadContext.Default)
            throw new InvalidOperationException("Expected private fixture code with the shared default-context runtime.");
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(owner, out var manifest);
        if (!loaded.Succeeded || manifest is null || !ReferenceEquals(manifest.OwnerAssembly, owner))
            throw new InvalidOperationException("Could not resolve the exact generated manifest owner.");
        var context = new SharpLinkRuntimeContextBuilder().Build([manifest]);
        try
        {
            var codec = context.Codecs.GetCodec<ImmutableArray<DecodeItem>>();
            if (!ReferenceEquals(codec.GetType().Assembly, owner) ||
                !ReferenceEquals(AssemblyLoadContext.GetLoadContext(codec.GetType().Assembly), alc))
                throw new InvalidOperationException("Expected the real generated managed codec in the exact private ALC.");
            var identity = new List<string>
            {
                codec.GetType().FullName ?? throw new InvalidOperationException("Missing codec name."),
                owner.ManifestModule.ModuleVersionId.ToString("D")
            };
            var states = new Workload[Fixture.Profiles.Length];
            for (var cell = 0; cell < states.Length; cell++)
            {
                var profile = Fixture.Profiles[cell];
                var payload = Fixture.Load(wireDirectory, profile);
                using var writer = new PooledByteBufferWriter();
                codec.Serialize(Fixture.MakeItems(profile.Count), writer);
                if (!writer.WrittenSpan.SequenceEqual(payload))
                    throw new InvalidOperationException($"Different generated wire bytes: {profile.Name}.");
                var sequence = Fixture.MakeSequence(payload, profile.Segmented);
                var result = codec.Deserialize(sequence);
                Fixture.Validate(profile, result);
                states[cell] = new Workload(sequence, Fixture.Stamp(result));
                identity.Add(profile.Name + ":" + Convert.ToHexStringLower(SHA256.HashData(payload)));
            }
            _ = Clock.CpuNanoseconds();
            _ = Stopwatch.GetTimestamp();
            return ((cell, budgetMs, chunk, inject) => Measure(codec, states[cell], budgetMs, chunk, inject),
                identity.ToArray(), context);
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long, long, int, long, int) Measure(
        IRpcCodec<ImmutableArray<DecodeItem>> codec, Workload state, int ms, int chunk, bool inject)
    {
        var budget = (long)ms * Stopwatch.Frequency / 1000;
        var count = 0;
        var checksum = 0L;
        var gc = GC.CollectionCount(0);
        var cpu = Clock.CpuNanoseconds();
        var start = Stopwatch.GetTimestamp();
        long now;
        do
        {
            var beforeChunk = Stopwatch.GetTimestamp();
            checksum += Fixture.Decode(codec, state.Sequence, chunk, inject: false);
            count += chunk;
            if (inject)
            {
                var work = Stopwatch.GetTimestamp() - beforeChunk;
                var until = Stopwatch.GetTimestamp() + (work + 49) / 50;
                while (Stopwatch.GetTimestamp() < until)
                    Thread.SpinWait(1);
            }
            now = Stopwatch.GetTimestamp();
        } while (now - start < budget);
        var cpuNs = Clock.CpuNanoseconds() - cpu;
        if (checksum != (long)state.Stamp * count)
            throw new InvalidOperationException("Wrong decode checksum.");
        return (now - start, cpuNs, count, checksum, GC.CollectionCount(0) - gc);
    }

    private readonly record struct Workload(ReadOnlySequence<byte> Sequence, int Stamp);

    private static class Clock
    {
        [DllImport("libc", EntryPoint = "clock_gettime")]
        private static extern int Read(int clock, out Timespec value);

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec { public long Seconds; public long Nanoseconds; }

        internal static long CpuNanoseconds()
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
                Read(3, out var value) != 0)
                throw new InvalidOperationException("Linux x64 calling-thread CPU clock is required.");
            return checked(value.Seconds * 1_000_000_000 + value.Nanoseconds);
        }
    }
}
