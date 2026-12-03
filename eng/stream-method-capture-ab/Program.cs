using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SharpLink.Abstractions;

// Isolated layout/access experiment: exact descriptor and identity definitions are
// extracted from the pinned production source. No network, codec, or per-item RPC work.
internal static class Program
{
    private const int Count = 65536;
    private static readonly RegisteredMethod[] Methods = new RegisteredMethod[Count];
    private static readonly DirectCapture[] Direct = new DirectCapture[Count];
    private static readonly SharedCapture[] Shared = new SharedCapture[Count];
    private static readonly object State = new();
    private static long Sink;
    private static object? Escape;
    private sealed class RegisteredMethod(RpcMethodDescriptor descriptor) : RpcMetricIdentity(descriptor)
    {
        internal readonly RpcMethodDescriptor Descriptor = descriptor;
    }

    private sealed class DirectCapture(RpcMethodDescriptor method, RpcMetricIdentity identity, object state)
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal long Read() => Handoff(method, identity, state);
    }

    private sealed class SharedCapture(RegisteredMethod method, object state)
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal long Read() => Handoff(method.Descriptor, method, state);
    }

    // Model the existing resolved invocation boundary (descriptor by value and
    // metric identity by reference). Identity is retained even with Meter off.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Handoff(RpcMethodDescriptor method, RpcMetricIdentity identity, object state)
    {
        GC.KeepAlive(identity);
        GC.KeepAlive(state);
        return method.MethodId + method.ContractId + (int)method.Kind + method.ClientStreamCount;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DirectCapture MakeDirect(RegisteredMethod method) => new(method.Descriptor, method, State);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SharedCapture MakeShared(RegisteredMethod method) => new(method, State);

    // Real compiler-generated async iterators, with the same capture distinction
    // as EnumerateModuleServerStream. Synchronous first MoveNext isolates handoff.
    private static async IAsyncEnumerable<long> DirectIterator(RpcMethodDescriptor method, RpcMetricIdentity identity, object state)
    {
        await Task.CompletedTask;
        yield return Handoff(method, identity, state);
    }

    private static async IAsyncEnumerable<long> SharedIterator(RegisteredMethod method, object state)
    {
        await Task.CompletedTask;
        yield return Handoff(method.Descriptor, method, state);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ReadIterator(IAsyncEnumerable<long> source)
    {
        var e = source.GetAsyncEnumerator();
        if (!e.MoveNextAsync().GetAwaiter().GetResult())
            throw new InvalidOperationException("missing item");
        var result = e.Current;
        if (e.MoveNextAsync().GetAwaiter().GetResult())
            throw new InvalidOperationException("unexpected item");
        e.DisposeAsync().GetAwaiter().GetResult();
        return result;
    }

    private static void Main()
    {
        Console.WriteLine($"runtime={RuntimeInformation.FrameworkDescription} arch={RuntimeInformation.ProcessArchitecture} descriptorBytes={Unsafe.SizeOf<RpcMethodDescriptor>()}");
        for (var i = 0; i < Count; i++)
        {
            Methods[i] = new RegisteredMethod(new RpcMethodDescriptor(23, i + 1, RpcMethodKind.ServerStreaming, true, false, false, null));
            Direct[i] = MakeDirect(Methods[i]);
            Shared[i] = MakeShared(Methods[i]);
        }

        // Equal results for the two representations, including across methods.
        for (var i = 0; i < Count; i++)
            if (Direct[i].Read() != Shared[i].Read()) throw new InvalidOperationException("mismatch");

        foreach (var scenario in new[] { "access-hot", "access-spread", "create-read-hot", "create-read-spread", "iterator-hot", "iterator-spread" })
        {
            var n = scenario.StartsWith("access") ? 8_388_608 : scenario.StartsWith("iterator") ? 262_144 : 1_048_576;
            for (var k = 0; k < 3; k++)
            {
                Run(scenario, false, 65536);
                Run(scenario, true, 65536);
            }

            var a = new List<double>(); var b = new List<double>(); var ratios = new List<double>();
            var aBytes = new List<double>(); var bBytes = new List<double>();
            // Pair adjacent arms; alternate which runs first (ABBA/BAAB).
            for (var pair = 0; pair < 12; pair++)
            {
                var sharedFirst = (pair & 1) != 0;
                var first = Run(scenario, sharedFirst, n);
                var second = Run(scenario, !sharedFirst, n);
                var x = sharedFirst ? second : first;
                var y = sharedFirst ? first : second;
                if (x.sum != y.sum) throw new InvalidOperationException("unequal work");
                a.Add(x.ns); b.Add(y.ns); ratios.Add(y.ns / x.ns); aBytes.Add(x.bytes); bBytes.Add(y.bytes);
                Console.WriteLine($"sample {scenario} {pair} order={(sharedFirst ? "BA" : "AB")} A={x.ns:F3}ns {x.bytes:F3}B B={y.ns:F3}ns {y.bytes:F3}B gen0={x.gc0}/{y.gc0}");
            }
            Console.WriteLine($"SUMMARY {scenario}: A={Median(a):F3}ns B={Median(b):F3}ns ratio={Median(ratios):F4} range={ratios.Min():F4}..{ratios.Max():F4} ABytes={Median(aBytes):F3} BBytes={Median(bBytes):F3} byteRanges={aBytes.Min():F3}..{aBytes.Max():F3}/{bBytes.Min():F3}..{bBytes.Max():F3}");
        }
        GC.KeepAlive(Escape);
        GC.KeepAlive(Sink);
    }

    private static double Median(List<double> data) { var sorted = data.Order().ToArray(); return (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) / 2; }

    private static (double ns, double bytes, int gc0, long sum) Run(string scenario, bool shared, int n)
    {
        // Keep GC active during measurements, but begin from comparable states.
        Escape = null;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var mask = scenario.EndsWith("hot") ? 0 : Count - 1;
        long sum = 0;
        var gc0 = GC.CollectionCount(0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        if (scenario.StartsWith("access"))
        {
            if (shared)
                for (var i = 0; i < n; i++) sum += Shared[(i * 40503) & mask].Read();
            else
                for (var i = 0; i < n; i++) sum += Direct[(i * 40503) & mask].Read();
        }
        else if (scenario.StartsWith("iterator"))
        {
            if (shared)
                for (var i = 0; i < n; i++) sum += ReadIterator(SharedIterator(Methods[(i * 40503) & mask], State));
            else
                for (var i = 0; i < n; i++)
                {
                    var method = Methods[(i * 40503) & mask];
                    sum += ReadIterator(DirectIterator(method.Descriptor, method, State));
                }
        }
        else
        {
            if (shared)
                for (var i = 0; i < n; i++) { var obj = MakeShared(Methods[(i * 40503) & mask]); Escape = obj; sum += obj.Read(); }
            else
                for (var i = 0; i < n; i++) { var obj = MakeDirect(Methods[(i * 40503) & mask]); Escape = obj; sum += obj.Read(); }
        }
        var end = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Sink = sum;
        return ((end - start) * (1_000_000_000.0 / Stopwatch.Frequency) / n, (double)bytes / n, GC.CollectionCount(0) - gc0, sum);
    }
}
