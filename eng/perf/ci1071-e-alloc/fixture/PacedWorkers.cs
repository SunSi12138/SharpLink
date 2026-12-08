using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Threading.Tasks;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

internal sealed class PacedWorkers
{
    internal const int CpuIntervalSeconds = 15;
    internal const int Slots = 32;
    private readonly int _seconds, _rate, _planned;
    private readonly State[] _states;
    private readonly CancellationToken _invocationToken, _enumerationToken;
    private readonly PeerCpuReader? _cpu;
    private readonly long[]? _offerLatency, _apiLatency, _launchDelay;
    private long _epoch;
    internal AllocationMark[] AllocationBySecond { get; }
    internal readonly record struct AllocationMark(long Ticks, long UtcTicks, long Bytes)
    {
        internal static AllocationMark Capture(long bytes) => new(Stopwatch.GetTimestamp(), DateTime.UtcNow.Ticks, bytes);
    }

    internal PacedWorkers(IPacedOutputStream stream, RpcMethodKind kind, int seconds, int rate, PeerCpuReader? cpu, bool tails, CancellationToken invocationToken, CancellationToken enumerationToken)
    {
        _seconds = seconds;
        _rate = rate;
        _planned = seconds == 0 ? 1 : seconds * rate;
        _cpu = cpu;
        AllocationBySecond = new AllocationMark[Math.Max(1, seconds) + 1];
        _invocationToken = invocationToken;
        _enumerationToken = enumerationToken;
        if (tails)
        {
            _offerLatency = new long[_planned];
            _apiLatency = new long[_planned];
            _launchDelay = new long[_planned];
        }
        _states = Enumerable.Range(0, Slots).Select(_ => new State(this, stream, kind)).ToArray();
    }

    internal sealed record Receipt(int Rate, int Seconds, int Planned, int Sent, long SentOrdinalSum,
        int NoWorker, int Late, int MaxConsecutiveMiss, int[] SentPerSecond, int[] CompletedPerSecond,
        int[] BusyPerSecond, int[] LatePerSecond, long PacerCpuTicks, long MaxWakeDelayTicks,
        long LastCompletionAfterWindowTicks, int InFlightLimit, CpuBoundary[] CpuBoundaries, TailReceipt? Tail,
        int GateRegistered, int GateConsumed, int InputOpened, int InputDisposed);
    internal readonly record struct Quantile(int Count, long P99, long P999);
    internal sealed record TailReceipt(int Count, long OfferP99, long OfferP999, long ApiP99, long ApiP999,
        long LaunchP99, long LaunchP999);
    internal readonly record struct CpuBoundary(int Second, long TargetTicks, long BeforeTicks, long AfterTicks,
        long ClientKernel, long ClientUser, long ServerKernel, long ServerUser, long PacerTicks);


    internal sealed class PeerCpuReader(Process client, Process server)
    {
        internal CpuBoundary Capture(int second, long due)
        {
            var start = Stopwatch.GetTimestamp();
            client.Refresh();
            server.Refresh();
            var ck = client.PrivilegedProcessorTime.Ticks;
            var cu = client.UserProcessorTime.Ticks;
            var sk = server.PrivilegedProcessorTime.Ticks;
            var su = server.UserProcessorTime.Ticks;
            return new(second, due, start, Stopwatch.GetTimestamp(), ck, cu, sk, su, WakeClock.ThreadingCpuTicks());
        }
    }

    internal static Quantile Summarize(long[] samples, int expected)
    {
        Array.Sort(samples);
        var offset = Array.FindIndex(samples, static ticks => ticks > 0);
        if (offset < 0 || samples.Length - offset != expected) throw new InvalidOperationException("Wrong tail denominator");
        long At(double fraction) => samples[offset + (int)Math.Ceiling(fraction * expected) - 1];
        return new(expected, At(.99), At(.999));
    }

    // Summarize has sorted each vector. Preserve all three marginal distributions
    // after drain, without adding stamps or I/O inside the measured call path.
    internal void SaveTailDistributions(string path, int counted)
    {
        using var output = new BinaryWriter(File.Create(path));
        output.Write(counted);
        Write(_offerLatency!);
        Write(_apiLatency!);
        Write(_launchDelay!);

        void Write(long[] sorted)
        {
            var offset = sorted.Length - counted;
            for (var i = offset; i < sorted.Length; i++)
                output.Write(sorted[i]);
        }
    }

    internal (Receipt Pace, int Completed, int Pending, Exception? Error) Run()
    {
        var freq = Stopwatch.Frequency;
        _epoch = Stopwatch.GetTimestamp() + freq / 50;
        var sentBySec = new int[Math.Max(1, _seconds)];
        var busyBySec = new int[sentBySec.Length];
        var lateBySec = new int[sentBySec.Length];
        var completedBySec = new int[_seconds + 1];
        CpuBoundary[] boundaries = _cpu is null ? [] : new CpuBoundary[_seconds / CpuIntervalSeconds + 1];
        var boundary = 0;
        int nextWorker = 0, sent = 0, busy = 0, late = 0, miss = 0, maxMiss = 0;
        long sentOrdinalSum = 0, maxWakeDelay = 0, pacingCpu = 0;
        var end = _epoch + _planned * freq / _rate;
        try
        {
            var cpuStart = WakeClock.ThreadingCpuTicks();
            for (var sequence = 0; sequence < _planned; sequence++)
            {
                var sec = sequence / _rate;
                var due = _epoch + sequence * freq / _rate;
                var until = _seconds == 0
                    ? _epoch + freq
                    : _epoch + (sequence + 1L) * freq / _rate;
                var woke = WakeClock.WaitUntil(due);
                maxWakeDelay = Math.Max(maxWakeDelay, woke - due);
                if (sequence % _rate == 0)
                    AllocationBySecond[sec] = AllocationMark.Capture(GC.GetTotalAllocatedBytes(precise: true));
                if (_cpu is not null && sequence % (_rate * CpuIntervalSeconds) == 0)
                    boundaries[boundary++] = _cpu.Capture(sec, due);

                var issued = false;
                if (Stopwatch.GetTimestamp() < until)
                {
                    for (var slot = 0; slot < _states.Length; slot++)
                    {
                        var i = (nextWorker + slot) % _states.Length;
                        if (!_states[i].TryIssue(sequence, due, until)) continue;
                        nextWorker = (i + 1) % _states.Length;
                        issued = true;
                        break;
                    }
                }

                if (issued)
                {
                    sent++;
                    sentOrdinalSum += sequence + 1;
                    sentBySec[sec]++;
                    miss = 0;
                }
                else
                {
                    maxMiss = Math.Max(maxMiss, ++miss);
                    if (Stopwatch.GetTimestamp() >= until) { late++; lateBySec[sec]++; }
                    else { busy++; busyBySec[sec]++; }
                }
            }

            WakeClock.WaitUntil(end);
            AllocationBySecond[^1] = AllocationMark.Capture(GC.GetTotalAllocatedBytes(precise: true));
            if (_cpu is not null) boundaries[boundary] = _cpu.Capture(_seconds, end);
            pacingCpu = WakeClock.ThreadingCpuTicks() - cpuStart;
        }
        finally
        {
            var start = Stopwatch.GetTimestamp();
            while (_states.Any(static state => state.InFlight))
            {
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("The exact issued calls did not drain");
                Thread.Sleep(1);
            }
        }

        foreach (var s in _states)
            for (var i = 0; i < completedBySec.Length; i++)
                completedBySec[i] += s.DoneBySecond[i];
        var n = _states.Sum(s => s.Done);
        var pending = _states.Sum(s => s.Pending);
        var last = _states.Max(s => s.LastCompletion);
        TailReceipt? tail = null;
        if (_offerLatency is not null)
        {
            var offer = Summarize(_offerLatency, n);
            var api = Summarize(_apiLatency!, n);
            var launch = Summarize(_launchDelay!, n);
            tail = new(n, offer.P99, offer.P999, api.P99, api.P999, launch.P99, launch.P999);
        }
        return (new(_rate, _seconds, _planned, sent, sentOrdinalSum, busy, late, maxMiss, sentBySec,
            completedBySec, busyBySec, lateBySec, pacingCpu, maxWakeDelay,
            Math.Max(0, last - end), Slots, boundaries, tail,
            _states.Sum(s => s.Gate.Registered),
            _states.Sum(s => s.Gate.Consumed),
            _states.Sum(s => s.Input.Opened), _states.Sum(s => s.Input.Disposed)), n, pending, _states.Select(w => w.Error).FirstOrDefault(e => e is not null));
    }

    private sealed class State
    {
        private readonly PacedWorkers _owner;
        private readonly IPacedOutputStream _stream;
        private readonly RpcMethodKind _kind;
        private readonly Action _complete;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;
        private int _inFlight, _sequence;
        private long _offered, _started;
        internal readonly int[] DoneBySecond;
        internal readonly StartGate Gate = new();
        internal readonly SingleItem Input = new();
        internal int Done, Pending;
        internal long LastCompletion;
        internal Exception? Error;

        internal State(PacedWorkers owner, IPacedOutputStream stream, RpcMethodKind kind)
        {
            _owner = owner;
            _stream = stream;
            _kind = kind;
            _complete = Complete;
            DoneBySecond = new int[owner._seconds + 1];
        }

        internal bool InFlight => Volatile.Read(ref _inFlight) != 0;

        internal bool TryIssue(int sequence, long due, long until)
        {
            if (InFlight) return false;
            var launch = Stopwatch.GetTimestamp();
            if (launch >= until) return false;
            // Only this pacer can take an available slot. The consumer releases it
            // after the prior result and its tail sample are fully published.
            Volatile.Write(ref _inFlight, 1);
            _sequence = sequence;
            _offered = due;
            _started = launch;
            try
            {
                if (_kind != RpcMethodKind.ServerStreaming) Input.Prepare(sequence + 1);
                var previous = BenchInterceptor.LaunchGate;
                BenchInterceptor.LaunchGate = Gate;
                try
                {
                    var call = _kind switch
                    {
                        RpcMethodKind.ServerStreaming => ReadOutputAsync(_stream.ReadAsync(sequence + 1, _owner._invocationToken), sequence + 1, _owner._enumerationToken),
                        RpcMethodKind.DuplexStreaming => ReadOutputAsync(_stream.EchoAsync(Input, _owner._invocationToken), sequence + 1, _owner._enumerationToken),
                        _ => throw new InvalidOperationException("Unknown streaming kind"),
                    };
                    _awaiter = call.ConfigureAwait(false).GetAwaiter();
                }
                finally { BenchInterceptor.LaunchGate = previous; }
                if (_awaiter.IsCompleted) throw new InvalidOperationException("The registered stream call must really suspend");
                Pending++;
                _awaiter.UnsafeOnCompleted(_complete);
                Gate.Publish();
            }
            catch (Exception error) { Error = error; Volatile.Write(ref _inFlight, 0); }
            return true;
        }

        private static async ValueTask<int> ReadOutputAsync(IAsyncEnumerable<int> stream, int ordinal, CancellationToken token)
        {
            await using var reader = stream.GetAsyncEnumerator(token);
            for (var i = 0; i < StreamWitness.OutputItems; i++)
            {
                if (!await reader.MoveNextAsync().ConfigureAwait(false) || reader.Current != ordinal + i)
                    throw new InvalidOperationException("Physical output missing or out of order");
            }
            if (await reader.MoveNextAsync().ConfigureAwait(false))
                throw new InvalidOperationException("Duplicate physical output");
            return ordinal;
        }

        private void Complete()
        {
            try
            {
                if (_awaiter.GetResult() != _sequence + 1)
                    throw new InvalidOperationException("Wrong streamed ordinal from the physical server");
                var end = Stopwatch.GetTimestamp();
                if (_owner._offerLatency is not null)
                {
                    _owner._offerLatency[_sequence] = Math.Max(1, end - _offered);
                    _owner._apiLatency![_sequence] = Math.Max(1, end - _started);
                    _owner._launchDelay![_sequence] = Math.Max(1, _started - _offered);
                }
                DoneBySecond[(int)Math.Clamp((end - _owner._epoch) / Stopwatch.Frequency, 0, _owner._seconds)]++;
                LastCompletion = end;
                Done++;
            }
            catch (Exception error) { Error = error; }
            finally
            {
                _awaiter = default;
                Volatile.Write(ref _inFlight, 0);
            }
        }
    }

    private static class WakeClock
    {
        // No backfill. EINTR rechecks the original absolute schedule.
        internal static long WaitUntil(long due)
        {
            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                var left = due - now;
                if (left <= 0) return now;
                var nanos = (left * 1_000_000_000L + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                var request = new Timespec(nanos / 1_000_000_000, nanos % 1_000_000_000);
                if (NanosecondsSleep(in request, 0) != 0 && Marshal.GetLastPInvokeError() != 4)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }
        }

        internal static long ThreadingCpuTicks()
        {
            const int clockThreadCpuTimeId = 3;
            if (ReadClock(clockThreadCpuTimeId, out var stamp) != 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            return stamp.Seconds * TimeSpan.TicksPerSecond + stamp.Nanoseconds / 100;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Timespec(long seconds, long nanoseconds)
        {
            internal long Seconds = seconds;
            internal long Nanoseconds = nanoseconds;
        }

        [DllImport("libc", EntryPoint = "nanosleep", SetLastError = true)]
        private static extern int NanosecondsSleep(in Timespec request, nint remain);
        [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
        private static extern int ReadClock(int id, out Timespec stamp);
    }
}
