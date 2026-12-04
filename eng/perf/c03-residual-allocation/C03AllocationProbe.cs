using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// Evidence only. The driver copies this into an isolated worktree; never ship it.
// Every scope encloses synchronous code only, preserves actual awaiter identity,
// and records exclusive current-thread allocated bytes after subtracting measured
// nested scopes. Unscoped process bytes remain unassigned.
public static class C03AllocationProbe
{
    public enum Site
    {
        ReadyAlreadyComplete, ReadyRegister, ReadyCachedDelegateMiss,
        DetachedRegister, GeneratedNeutralBuilderRegister, GeneratedFallbackRegister,
        GeneratedOwnerMiss, GeneratedOutputRegisterPending, GeneratedOutputRegisterCompleted,
        GeneratedOutputPublish, HandlerRegister, HandlerPublish,
        WakeIdleArm, WakeTimedArm, WakeIdleRegisterPending, WakeIdleRegisterCompleted,
        WakeTimedRegisterPending, WakeTimedRegisterCompleted, WakeContextRegisterPending,
        WakeContextRegisterCompleted, WakeSignalPublish, WakeLatchedPublish, WakeDeadlinePublish,
        SendClientGetSpan, SendServerGetSpan, SendClientFlushStart, SendServerFlushStart,
        SendClientAdvance, SendServerAdvance, ReadStart, ReadAdvance, ReadAwaitStart,
        PacketWriterRent, PacketWriterReturn, ClientRegisterPending, ClientRegisterCompleted,
        ClientPublish, ArrayPoolOutside,
        CalibrateParent, CalibrateChild, CalibrateEarly, CalibrateLate
    }

    private const int Windows = 64;
    private const long Closed = 1L << 31;
    private const long CountMask = Closed - 1;
    private const int Calls = 0, Inclusive = 1, Exclusive = 2, Positive = 3,
        Size32 = 4, Size64 = 5, Size4120 = 6, OtherPositive = 7, OtherBytes = 8,
        ArrayEvents = 9, ArrayElements = 10, Array4096 = 11,
        ArrayPooled = 12, ArrayOversized = 13, ArrayExhausted = 14, ArrayOtherReason = 15;
    private const int Metrics = 16;
    private static readonly Site[] Sites = Enum.GetValues<Site>();
    private static readonly long[,,] Counters = new long[Windows, Sites.Length, Metrics];
    private static readonly string[] Names = Enum.GetNames<Site>();
    private static long s_gate = Closed;
    private static int s_nextWindow;
    private static bool s_enabled;
    private static byte[]? s_calibrationEscape;
    [ThreadStatic] private static int t_window;
    [ThreadStatic] private static int t_site;
    [ThreadStatic] private static long t_children;

    // Source-only pre-status observations are hints, not a claim that the
    // completion sentinel cannot win after GetStatus and before OnCompleted.
    public static Scope Register(bool complete, Site pending, Site completed)
        => Enter(complete ? completed : pending);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Scope Enter(Site site)
    {
        if (!s_enabled)
            return default;
        while (true)
        {
            var gate = Volatile.Read(ref s_gate);
            if ((gate & Closed) != 0)
                return default;
            if ((gate & CountMask) == CountMask)
                throw new InvalidOperationException("Probe scope count overflow.");
            if (Interlocked.CompareExchange(ref s_gate, gate + 1, gate) != gate)
                continue;
            var window = (int)(gate >> 32);
            var scope = new Scope(window, (int)site, t_window, t_site, t_children,
                GC.GetAllocatedBytesForCurrentThread());
            t_window = window;
            t_site = (int)site;
            t_children = 0;
            return scope;
        }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly int _window, _site, _parentWindow, _parentSite;
        private readonly long _parentChildren, _start;
        internal Scope(int window, int site, int parentWindow, int parentSite, long parentChildren, long start)
            => (_window, _site, _parentWindow, _parentSite, _parentChildren, _start) =
                (window, site, parentWindow, parentSite, parentChildren, start);

        public void Dispose()
        {
            if (_window == 0)
                return;
            var inclusive = GC.GetAllocatedBytesForCurrentThread() - _start;
            var exclusive = inclusive - t_children;
            // No scope may cross an await, thread hop, or non-LIFO exit.
            if (t_window != _window || t_site != _site || exclusive < 0)
                throw new InvalidOperationException("Invalid allocation scope nesting.");
            t_window = _parentWindow;
            t_site = _parentSite;
            t_children = _parentChildren + (_parentWindow == _window ? inclusive : 0);
            Interlocked.Increment(ref Counters[_window, _site, Calls]);
            Interlocked.Add(ref Counters[_window, _site, Inclusive], inclusive);
            Interlocked.Add(ref Counters[_window, _site, Exclusive], exclusive);
            if (exclusive != 0)
            {
                Interlocked.Increment(ref Counters[_window, _site, Positive]);
                var bucket = exclusive switch { 32 => Size32, 64 => Size64, 4120 => Size4120, _ => OtherPositive };
                Interlocked.Increment(ref Counters[_window, _site, bucket]);
                if (bucket == OtherPositive)
                    Interlocked.Add(ref Counters[_window, _site, OtherBytes], exclusive);
            }
            // Last operation: Close waits for all scopes belonging to this window.
            Interlocked.Decrement(ref s_gate);
        }
    }

    public static void Note(Site site)
    {
        using var probe = Enter(site);
    }

    public static int BeginWindow()
    {
        if (!s_enabled)
            return 0;
        if ((Volatile.Read(ref s_gate) & (Closed | CountMask)) != Closed || t_window != 0)
            throw new InvalidOperationException("Previous probe window not closed.");
        var window = ++s_nextWindow;
        if (window >= Windows)
            throw new InvalidOperationException("Too many probe windows.");
        Volatile.Write(ref s_gate, (long)window << 32);
        return window;
    }

    public static long CloseWindow(int window)
    {
        if (window == 0)
            return 0;
        var gate = Interlocked.Or(ref s_gate, Closed);
        if ((gate & Closed) != 0 || (int)(gate >> 32) != window)
            throw new InvalidOperationException("Unexpected probe window close.");
        var inFlight = gate & CountMask;
        var start = Stopwatch.GetTimestamp();
        var spinner = new SpinWait();
        while ((Volatile.Read(ref s_gate) & CountMask) != 0)
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(5))
                throw new TimeoutException("Allocation scopes did not drain.");
            spinner.SpinOnce();
        }
        return inFlight;
    }

    public sealed record Row(string Site, long Calls, long InclusiveBytes, long ExclusiveBytes,
        long AllocatingScopes, long Exactly32ByteScopes, long Exactly64ByteScopes, long Exactly4120ByteScopes,
        long OtherAllocatingScopes, long OtherExclusiveBytes, long ArrayAllocatedEvents,
        long ArrayAllocatedElements, long Array4096Events, long ArrayPooledEvents,
        long ArrayOverMaximumEvents, long ArrayPoolExhaustedEvents, long ArrayOtherReasonEvents);
    public sealed record Window(int Id, long OpenScopesAtClose, Row[] Sites);

    // Called after the process-wide drained-byte snapshot, never in the counted interval.
    public static Window Snapshot(int window, long openAtClose)
    {
        if (window == 0)
            return new Window(0, 0, []);
        var rows = new Row[Sites.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            long Read(int metric) => Volatile.Read(ref Counters[window, i, metric]);
            rows[i] = new Row(Names[i], Read(Calls), Read(Inclusive), Read(Exclusive), Read(Positive),
                Read(Size32), Read(Size64), Read(Size4120), Read(OtherPositive), Read(OtherBytes),
                Read(ArrayEvents), Read(ArrayElements), Read(Array4096), Read(ArrayPooled),
                Read(ArrayOversized), Read(ArrayExhausted), Read(ArrayOtherReason));
        }
        return new Window(window, openAtClose, rows);
    }

    // Run before creating the fixture. This validates nested allocation accounting
    // and the local CLR's real early/late registration byte signature. The static
    // callback and wait handle are created before counting.
    public static Window InitializeAndCalibrate(bool enable)
    {
        s_enabled = true;
        using var done = new ManualResetEventSlim(false);
        Action<object?> signal = static state => ((ManualResetEventSlim)state!).Set();
        void Probe(bool late)
        {
            done.Reset();
            var core = new ManualResetValueTaskSourceCore<bool>();
            if (late) core.SetResult(true);
            using (Enter(late ? Site.CalibrateLate : Site.CalibrateEarly))
                core.OnCompleted(signal, done, core.Version, ValueTaskSourceOnCompletedFlags.None);
            if (!late) core.SetResult(true);
            if (!done.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Calibration continuation did not run.");
            _ = core.GetResult(core.Version);
        }
        // Warm runtime/threadpool and every measurement primitive.
        var warm = BeginWindow();
        using (Enter(Site.CalibrateParent))
        {
            Volatile.Write(ref s_calibrationEscape, new byte[128]);
            using (Enter(Site.CalibrateChild))
                Volatile.Write(ref s_calibrationEscape, new byte[512]);
        }
        Probe(false);
        Probe(true);
        _ = CloseWindow(warm);
        _ = Snapshot(warm, 0);
        var childBefore = GC.GetAllocatedBytesForCurrentThread();
        Volatile.Write(ref s_calibrationEscape, new byte[512]);
        var expectedChild = GC.GetAllocatedBytesForCurrentThread() - childBefore;
        var parentBefore = GC.GetAllocatedBytesForCurrentThread();
        Volatile.Write(ref s_calibrationEscape, new byte[128]);
        var expectedParent = GC.GetAllocatedBytesForCurrentThread() - parentBefore;
        var measured = BeginWindow();
        using (Enter(Site.CalibrateParent))
        {
            Volatile.Write(ref s_calibrationEscape, new byte[128]);
            using (Enter(Site.CalibrateChild))
                Volatile.Write(ref s_calibrationEscape, new byte[512]);
        }
        for (var i = 0; i < 64; i++)
        {
            Probe(false);
            Probe(true);
        }
        var result = Snapshot(measured, CloseWindow(measured));
        var parent = result.Sites[(int)Site.CalibrateParent];
        var child = result.Sites[(int)Site.CalibrateChild];
        Volatile.Write(ref s_calibrationEscape, null);
        if (expectedParent <= 0 || expectedChild <= 0 ||
            parent.ExclusiveBytes != expectedParent || child.ExclusiveBytes != expectedChild ||
            parent.InclusiveBytes != expectedParent + expectedChild ||
            parent.Calls != 1 || child.Calls != 1 ||
            result.Sites[(int)Site.CalibrateEarly].Calls != 64 ||
            result.Sites[(int)Site.CalibrateLate].Calls != 64)
            throw new InvalidOperationException("Scoped allocation calibration failed.");
        s_enabled = enable;
        return result;
    }

    public static Window CalibrateArrayEvents()
    {
        var pool = ArrayPool<byte>.Create(maxArrayLength: 4096, maxArraysPerBucket: 1);
        var warm = BeginWindow();
        byte[] first;
        using (Enter(Site.ArrayPoolOutside)) first = pool.Rent(4096);
        var result = Snapshot(warm, CloseWindow(warm));
        pool.Return(first);
        if (result.Sites[(int)Site.ArrayPoolOutside].Array4096Events != 1)
            throw new InvalidOperationException("Expected one exact ArrayPool allocation event from fresh private pool.");
        return result;
    }

    // Separate arm only: synchronous ArrayPool BufferAllocated events are not
    // sampled. EventListener/runtime overhead is deliberately NOT subtracted.
    // The length is the provider's element count, not inferred allocated bytes.
    public sealed class ArrayListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (data.EventId != 2 || data.Payload is not { Count: 5 } p ||
                p[1] is not int length)
                return;
            var reason = p[4] switch { int value => value, Enum value => Convert.ToInt32(value), _ => -1 };
            if (t_window == 0)
            {
                using var outside = Enter(Site.ArrayPoolOutside);
                CountArray(length, reason);
            }
            else
                CountArray(length, reason);
        }

        private static void CountArray(int length, int reason)
        {
            if (t_window == 0)
                return;
            Interlocked.Increment(ref Counters[t_window, t_site, ArrayEvents]);
            Interlocked.Add(ref Counters[t_window, t_site, ArrayElements], length);
            if (length == 4096)
                Interlocked.Increment(ref Counters[t_window, t_site, Array4096]);
            var index = reason switch { 0 => ArrayPooled, 1 => ArrayOversized, 2 => ArrayExhausted, _ => ArrayOtherReason };
            Interlocked.Increment(ref Counters[t_window, t_site, index]);
        }
    }
}
