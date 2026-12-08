using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks.Sources;
using OldBuilder = SharpLink.ClientBaseline.PlainOneWayValueTaskMethodBuilder;
using NewBuilder = SharpLink.Client.PlainOneWayValueTaskMethodBuilder;

internal static class Program
{
    private sealed class Marker { }
    private const int Reps = 2_000_000;
    private const int Rounds = 8;
    private static readonly FieldInfo Backing = typeof(ValueTask).GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ValueTask backing-field shape changed: update diagnostic only");

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentProcessorNumber();

    [AsyncMethodBuilder(typeof(OldBuilder))]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask OldAsync<T>(ValueTask wait, T? owner) where T : class
    {
        await wait.ConfigureAwait(false);
        GC.KeepAlive(owner);
    }

    [AsyncMethodBuilder(typeof(NewBuilder))]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask NewAsync<T>(ValueTask wait, T? owner) where T : class
    {
        await wait.ConfigureAwait(false);
        GC.KeepAlive(owner);
    }

    private sealed class Source : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;
        public int Subscribed;
        public int Consumed;
        public ValueTask Rent() => new(this, _core.Version);
        public void Release() => _core.SetResult(true);
        public void Reset() => _core.Reset();
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void GetResult(short token)
        {
            _ = _core.GetResult(token);
            Consumed++;
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            Subscribed++;
        }
    }

    private record Measurement(string Kind, int Round, int Position, string Arm, int Operations, int Registered, int Consumed,
        ulong Cycles, long StopwatchTicks, long Bytes, uint ProcessorBefore, uint ProcessorAfter)
    {
        public double CyclesPerOp => (double)Cycles / Operations;
        public double NsPerOp => StopwatchTicks * 1e9 / Stopwatch.Frequency / Operations;
    }

    private static ulong ThreadCycles(nint thread) =>
        QueryThreadCycleTime(thread, out var cycles) ? cycles : throw new InvalidOperationException("no thread cycle counter");

    private static Measurement Measure(string kind, int round, int pos, string arm, int count, bool pending)
    {
        var source = new Source();
        Func<ValueTask, Marker?, ValueTask> invoke = arm == "A" ? OldAsync<Marker> : NewAsync<Marker>;
        var thread = GetCurrentThread();
        var processor = GetCurrentProcessorNumber();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var cycles = ThreadCycles(thread);
        if (pending)
        {
            for (int i = 0; i < count; i++)
            {
                var receipt = invoke(source.Rent(), null);
                if (receipt.IsCompleted) throw new InvalidOperationException("not pending");
                source.Release();
                receipt.GetAwaiter().GetResult();
                source.Reset();
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
                invoke(default, null).GetAwaiter().GetResult();
        }
        var lastCycles = ThreadCycles(thread);
        var end = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        int expected = pending ? count : 0;
        if (source.Subscribed != expected || source.Consumed != expected)
            throw new InvalidOperationException("incorrect registration/consumption witness");
        if (processor != GetCurrentProcessorNumber())
            throw new InvalidOperationException("measurement thread moved CPUs");
        return new(kind, round, pos, arm, count, source.Subscribed, source.Consumed,
            lastCycles - cycles, end - start, allocated, processor, GetCurrentProcessorNumber());
    }

    private static void CheckStaticControls()
    {
        foreach (Func<ValueTask, Marker?, ValueTask> invoke in new Func<ValueTask, Marker?, ValueTask>[] { OldAsync<Marker>, NewAsync<Marker> })
        {
            var sync = invoke(default, null);
            if (!sync.IsCompletedSuccessfully || !sync.Equals(default(ValueTask)) || Backing.GetValue(sync) is not null)
                throw new InvalidOperationException("sync call published a backing receipt");
            sync.GetAwaiter().GetResult();
            var source = new Source();
            var pending = invoke(source.Rent(), null);
            if (pending.IsCompleted || Backing.GetValue(pending) is not IValueTaskSource)
                throw new InvalidOperationException("non-collectible pending call failed to use the pooled source");
            source.Release();
            pending.GetAwaiter().GetResult();
            if (source.Subscribed != 1 || source.Consumed != 1)
                throw new InvalidOperationException("non-collectible pending ownership did not settle once");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunCollectible(bool candidate)
    {
        var context = new AssemblyLoadContext(candidate ? "new" : "old", isCollectible: true);
        var weak = new WeakReference(context);
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Program).Assembly.Location);
            var marker = assembly.GetType(typeof(Marker).FullName!, throwOnError: true)!;
            if (!marker.IsCollectible || AssemblyLoadContext.GetLoadContext(marker.Assembly) != context)
                throw new InvalidOperationException("did not obtain a true independent collectible type");
            var method = typeof(Program).GetMethod(candidate ? nameof(NewAsync) : nameof(OldAsync), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(marker);
            var source = new Source();
            var pending = (ValueTask)method.Invoke(null, new object?[] { source.Rent(), null })!;
            if (pending.IsCompleted || Backing.GetValue(pending) is not Task)
                throw new InvalidOperationException("collectible pending call must use ordinary Task storage");
            source.Release();
            pending.GetAwaiter().GetResult();
            if (source.Subscribed != 1 || source.Consumed != 1)
                throw new InvalidOperationException("collectible pending ownership did not settle once");
        }
        finally { context.Unload(); }
        return weak;
    }

    private static void CheckCollectibleControls()
    {
        var oldContext = RunCollectible(false);
        var newContext = RunCollectible(true);
        for (int i = 0; (oldContext.IsAlive || newContext.IsAlive) && i < 30; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(10);
        }
        if (oldContext.IsAlive || newContext.IsAlive)
            throw new InvalidOperationException($"collectible storage was retained (old {oldContext.IsAlive}, new {newContext.IsAlive})");
    }

    private static int Main(string[] args)
    {
        CheckStaticControls();
        CheckCollectibleControls();
        Console.WriteLine($"Controls passed (source-free sync, pending one registration/consumption, real collectible ALC released) on {Environment.Version}");
        if (args.Length == 0)
            return 0;
        if (args.Length != 1 || !OperatingSystem.IsWindows())
            throw new ArgumentException("CPU diagnostic requires the isolated hosted Windows lane and one report path");
        using var proc = Process.GetCurrentProcess();
        var allowed = (nuint)proc.ProcessorAffinity;
        var mask = allowed & unchecked((nuint)0 - allowed);
        var thread = GetCurrentThread();
        var previous = SetThreadAffinityMask(thread, mask);
        if (previous == 0)
            throw new InvalidOperationException("unable to pin measurement thread");
        try
        {
            var results = new List<Measurement>();
            foreach (bool pending in new[] { true, false })
            {
                foreach (string warm in new[] { "A", "B", "B", "A" })
                    _ = Measure("warm", -1, 0, warm, 300_000, pending);
                // Both directions appear adjacent. Mirroring the second block also
                // yields same-arm A/A and B/B controls with compiler-identical code.
                for (int round = 0; round < Rounds; round++)
                {
                    var sequence = round % 2 == 0 ? new[] { "A", "B", "B", "A" } : new[] { "B", "A", "A", "B" };
                    for (int position = 0; position < sequence.Length; position++)
                        results.Add(Measure(pending ? "pending" : "sync", round, position, sequence[position], Reps, pending));
                }
            }
            File.WriteAllText(args[0], JsonSerializer.Serialize(new
            {
                runtime = Environment.Version.ToString(), freq = Stopwatch.Frequency, mask = (ulong)mask,
                os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                control = "exact linked builder sources, genuine pending and sync controls, collectible ALC unload",
                results
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        finally { _ = SetThreadAffinityMask(thread, previous); }
    }
}
