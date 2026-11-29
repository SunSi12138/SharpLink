using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// #1001 T07. This probe controls ordering at the same ConfigureAwait(false) boundary as the
// send pump. It measures allocation per controlled wake; it cannot measure how often the race
// occurs in real traffic or establish whole-pump/RPC allocation.
internal static class WakeupLateRegistrationEvidenceRunner
{
    private const int Operations = 4096;
    private const int WarmupOperations = 1024;
    private const int SampleCount = 7;
    private const int AllocationControlPayloadBytes = 512;
    private static readonly TimeSpan ResumeWatchdog = TimeSpan.FromSeconds(10);

    internal static void Run(string[] args)
    {
        if (args.Length > 1 || (args.Length == 1 && args[0] != "--smoke"))
            throw new ArgumentException("Expected no options, or --smoke to check ordering without measuring.");

        Case[] cases = [Case.CompleteBeforeStatus, Case.RegisterThenSignal, Case.SignalThenRegister, Case.AllocationControl];
        using var probe = new Probe();
        if (args.Length == 1)
        {
            foreach (var scenario in cases)
                probe.Run(scenario, 8);
            Console.WriteLine("Wakeup late-registration ordering smoke passed.");
            return;
        }

        foreach (var scenario in cases)
            probe.Run(scenario, WarmupOperations);

        // Rotate order so no scenario consistently gets the first or final measurement window.
        var samples = new Sample[SampleCount * cases.Length];
        for (var round = 0; round < SampleCount; round++)
        {
            for (var slot = 0; slot < cases.Length; slot++)
            {
                var scenario = cases[(slot + round) % cases.Length];
                var processBefore = GC.GetTotalAllocatedBytes(precise: true);
                var threadBefore = GC.GetAllocatedBytesForCurrentThread();
                probe.Run(scenario, Operations);
                var threadBytes = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
                var processBytes = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
                if (scenario == Case.AllocationControl &&
                    threadBytes < (long)Operations * AllocationControlPayloadBytes)
                {
                    throw new InvalidOperationException("The registering-thread allocation counter missed the positive control.");
                }

                samples[round * cases.Length + slot] = new(
                    round, scenario.ToString(), Operations, threadBytes, processBytes);
            }
        }

        // Thread bytes are the primary attribution: the registering thread also publishes the
        // wake in this fixture. Process bytes include all worker/runtime allocations and are
        // diagnostic, not subtracted from the primary counts.
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            OS = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            System.Runtime.GCSettings.IsServerGC,
            RuntimeAssembly = typeof(WakeupSignal).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            WarmupOperations,
            AllocationControlPayloadBytes,
            Samples = samples
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private enum Case
    {
        CompleteBeforeStatus,
        RegisterThenSignal,
        SignalThenRegister,
        AllocationControl
    }

    private readonly record struct Sample(
        int Round, string Scenario, int Operations, long RegisteringThreadBytes, long ProcessBytes);

    private sealed class Probe : IDisposable
    {
        private readonly WakeupSignal _signal = new();
        private readonly AutoResetEvent _resumed = new(initialState: false);
        private readonly Action _resume;
        private int _resumeCount;
        private int _resumeThreadId;

        internal Probe() => _resume = Resume;

        private void Resume()
        {
            _resumeThreadId = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref _resumeCount);
            _resumed.Set();
        }

        internal void Run(Case scenario, int count)
        {
            var registeringThreadId = Environment.CurrentManagedThreadId;
            for (var i = 0; i < count; i++)
            {
                var awaiter = _signal.WaitAsync().ConfigureAwait(false).GetAwaiter();
                var resumesBefore = Volatile.Read(ref _resumeCount);
                if (scenario == Case.CompleteBeforeStatus)
                {
                    _signal.Signal();
                    if (!awaiter.IsCompleted || !awaiter.GetResult())
                        throw new InvalidOperationException("The already-completed wake must be consumed synchronously.");
                    continue;
                }

                if (awaiter.IsCompleted)
                    throw new InvalidOperationException("The consumer did not observe an incomplete wake before registration.");
                if (scenario == Case.SignalThenRegister)
                {
                    // Complete between the pending-status observation and registration, then
                    // register anyway, as an async state machine does after testing IsCompleted.
                    _signal.Signal();
                    if (!awaiter.IsCompleted)
                        throw new InvalidOperationException("The wake did not complete before continuation registration.");
                    awaiter.UnsafeOnCompleted(_resume);
                }
                else
                {
                    awaiter.UnsafeOnCompleted(_resume);
                    _signal.Signal();
                }

                if (!_resumed.WaitOne(ResumeWatchdog))
                    throw new TimeoutException("The wake continuation did not resume.");
                if (_resumeThreadId == registeringThreadId || Volatile.Read(ref _resumeCount) != resumesBefore + 1)
                    throw new InvalidOperationException("The wake must resume exactly once without calling inline.");
                if (!awaiter.GetResult())
                    throw new InvalidOperationException("The producer's wake did not return true.");

                if (scenario == Case.AllocationControl)
                    AllocatePositiveControl();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AllocatePositiveControl() => GC.KeepAlive(new byte[AllocationControlPayloadBytes]);

        public void Dispose() => _resumed.Dispose();
    }
}
