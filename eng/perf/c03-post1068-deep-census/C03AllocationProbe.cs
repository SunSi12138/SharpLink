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
/// <summary>Evidence-only, synchronous allocation-scope census shared by the temporary diagnostic assemblies.</summary>
public static class C03AllocationProbe
{
    /// <summary>Distinct instrumented code sites; each has independent window counters.</summary>
    public enum Site
    {
        /// <summary>Ready invocation already completed before registration.</summary>
        ReadyAlreadyComplete,
        /// <summary>Ready invocation continuation registration.</summary>
        ReadyRegister,
        /// <summary>Creation of the ready invocation cached delegate.</summary>
        ReadyCachedDelegateMiss,
        /// <summary>Detached response continuation registration.</summary>
        DetachedRegister,
        /// <summary>Generated owner neutral builder registration.</summary>
        GeneratedNeutralBuilderRegister,
        /// <summary>Generated owner delegate fallback registration.</summary>
        GeneratedFallbackRegister,
        /// <summary>Generated owner creation on a pool miss.</summary>
        GeneratedOwnerMiss,
        /// <summary>Generated output registration observed pending.</summary>
        GeneratedOutputRegisterPending,
        /// <summary>Generated output registration observed completed.</summary>
        GeneratedOutputRegisterCompleted,
        /// <summary>Generated output source publication.</summary>
        GeneratedOutputPublish,
        /// <summary>Generated owner late output work-item enqueue.</summary>
        GeneratedOutputQueue,
        /// <summary>Whole synchronous call-state rent, including reset and cancellation registration.</summary>
        CallStateRent,
        /// <summary>Actual construction of a new call state after a pool miss.</summary>
        CallStateNew,
        /// <summary>Successful home-shard rent.</summary>
        CallStateLocalHit,
        /// <summary>Successful cross-shard rent.</summary>
        CallStateDonorHit,
        /// <summary>Nonempty observed donor whose gate could not be entered.</summary>
        CallStateDonorBusy,
        /// <summary>Donor observed nonempty but empty after entering its gate.</summary>
        CallStateDonorRacedEmpty,
        /// <summary>Rent miss with at least one observed busy nonempty donor.</summary>
        CallStateMissBusy,
        /// <summary>Rent miss with a raced-empty donor but no observed busy nonempty donor.</summary>
        CallStateMissRacedEmpty,
        /// <summary>Rent miss with all inspected shards observed empty, not an atomic inventory.</summary>
        CallStateMissObservedEmpty,
        /// <summary>Synchronous physical cleanup and retention join.</summary>
        CallStateReturnCore,
        /// <summary>Synchronous resource cleanup.</summary>
        CallStateClearResources,
        /// <summary>Whole synchronous pool retention attempt.</summary>
        CallStateRetain,
        /// <summary>Successful home-shard retention.</summary>
        CallStateRetainLocal,
        /// <summary>Successful cross-shard retention.</summary>
        CallStateRetainDonor,
        /// <summary>Retention miss with at least one observed busy nonfull shard.</summary>
        CallStateRetainBusy,
        /// <summary>Retention miss without an observed busy nonfull shard; not atomic inventory.</summary>
        CallStateRetainNoSpace,
        /// <summary>First allocation of a shard storage array.</summary>
        CallStateShardArray,
        /// <summary>Cached ready delegate missing during first rental of its owner.</summary>
        ReadyDelegateFirstLease,
        /// <summary>Cached ready delegate missing during a later rental of its owner.</summary>
        ReadyDelegateLaterLease,
        /// <summary>Synchronous ready-response continuation extent.</summary>
        ReadyResume,
        /// <summary>Synchronous initiation of the real asynchronous response helper.</summary>
        ReadyResponseStart,
        /// <summary>Synchronous detached-response consumption and join.</summary>
        DetachedConsume,
        /// <summary>Construction on a packet writer pool miss.</summary>
        PacketWriterNew,
        /// <summary>Activation of an actual packet writer lease.</summary>
        PacketWriterActivate,
        /// <summary>Returning a retained packet writer to the queue.</summary>
        PacketWriterEnqueue,
        /// <summary>Generated owner context-aware output registration.</summary>
        GeneratedContextRegister,
        /// <summary>Benchmark worker signal publication once per window.</summary>
        HarnessSignalRelease,
        /// <summary>Benchmark worker signal registration once per window.</summary>
        HarnessSignalRegister,
        /// <summary>Benchmark physical drain polling at a window boundary.</summary>
        HarnessDrain,
        /// <summary>Original handler source registration.</summary>
        HandlerRegister,
        /// <summary>Original handler source publication.</summary>
        HandlerPublish,
        /// <summary>Idle wake signal arming.</summary>
        WakeIdleArm,
        /// <summary>Timed wake signal arming.</summary>
        WakeTimedArm,
        /// <summary>Idle wake registration observed pending.</summary>
        WakeIdleRegisterPending,
        /// <summary>Idle wake registration observed completed.</summary>
        WakeIdleRegisterCompleted,
        /// <summary>Timed wake registration observed pending.</summary>
        WakeTimedRegisterPending,
        /// <summary>Timed wake registration observed completed.</summary>
        WakeTimedRegisterCompleted,
        /// <summary>Context-bearing wake registration observed pending.</summary>
        WakeContextRegisterPending,
        /// <summary>Context-bearing wake registration observed completed.</summary>
        WakeContextRegisterCompleted,
        /// <summary>Wake publication on the direct signal path.</summary>
        WakeSignalPublish,
        /// <summary>Wake publication on the latched signal path.</summary>
        WakeLatchedPublish,
        /// <summary>Wake publication by the deadline.</summary>
        WakeDeadlinePublish,
        /// <summary>Client transport output span acquisition.</summary>
        SendClientGetSpan,
        /// <summary>Server transport output span acquisition.</summary>
        SendServerGetSpan,
        /// <summary>Client transport flush initiation.</summary>
        SendClientFlushStart,
        /// <summary>Server transport flush initiation.</summary>
        SendServerFlushStart,
        /// <summary>Client transport output advance.</summary>
        SendClientAdvance,
        /// <summary>Server transport output advance.</summary>
        SendServerAdvance,
        /// <summary>Transport read initiation.</summary>
        ReadStart,
        /// <summary>Transport input advancement.</summary>
        ReadAdvance,
        /// <summary>Transport read helper initiation.</summary>
        ReadAwaitStart,
        /// <summary>RPC packet writer rental.</summary>
        PacketWriterRent,
        /// <summary>RPC packet writer return.</summary>
        PacketWriterReturn,
        /// <summary>Client result source registration observed pending.</summary>
        ClientRegisterPending,
        /// <summary>Client result source registration observed completed.</summary>
        ClientRegisterCompleted,
        /// <summary>Client result source publication.</summary>
        ClientPublish,
        /// <summary>ArrayPool allocation event outside an instrumented site.</summary>
        ArrayPoolOutside,
        /// <summary>Parent scope in nested-byte calibration.</summary>
        CalibrateParent,
        /// <summary>Child scope in nested-byte calibration.</summary>
        CalibrateChild,
        /// <summary>Early source registration calibration.</summary>
        CalibrateEarly,
        /// <summary>Late source registration calibration.</summary>
        CalibrateLate,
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
    /// <summary>Enters a registration site selected from the observed source status.</summary>
    public static Scope Register(bool complete, Site pending, Site completed)
        => Enter(complete ? completed : pending);

    /// <summary>Opens a synchronous current-thread allocation scope, or an inactive scope outside a window.</summary>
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

    /// <summary>Stack-disciplined scope recording inclusive and nested-exclusive allocated bytes.</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly int _window, _site, _parentWindow, _parentSite;
        private readonly long _parentChildren, _start;
        internal Scope(int window, int site, int parentWindow, int parentSite, long parentChildren, long start)
            => (_window, _site, _parentWindow, _parentSite, _parentChildren, _start) =
                (window, site, parentWindow, parentSite, parentChildren, start);

        /// <summary>Closes the scope on its original thread and publishes its counters.</summary>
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

    /// <summary>Records a branch occurrence with an empty synchronous scope.</summary>
    public static void Note(Site site)
    {
        using var probe = Enter(site);
    }

    /// <summary>Opens the next fixed measurement window, or returns zero when disabled.</summary>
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

    /// <summary>Closes entry, joins active scopes and returns the count in flight at closure.</summary>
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

    /// <summary>Immutable counters for one allocation site.</summary>
    public sealed class Row
    {
        /// <summary>Creates a cold, immutable diagnostic receipt.</summary>
        public Row(string site, long calls, long inclusiveBytes, long exclusiveBytes, long allocatingScopes, long exactly32ByteScopes, long exactly64ByteScopes, long exactly4120ByteScopes, long otherAllocatingScopes, long otherExclusiveBytes, long arrayAllocatedEvents, long arrayAllocatedElements, long array4096Events, long arrayPooledEvents, long arrayOverMaximumEvents, long arrayPoolExhaustedEvents, long arrayOtherReasonEvents)
        {
            Site = site;
            Calls = calls;
            InclusiveBytes = inclusiveBytes;
            ExclusiveBytes = exclusiveBytes;
            AllocatingScopes = allocatingScopes;
            Exactly32ByteScopes = exactly32ByteScopes;
            Exactly64ByteScopes = exactly64ByteScopes;
            Exactly4120ByteScopes = exactly4120ByteScopes;
            OtherAllocatingScopes = otherAllocatingScopes;
            OtherExclusiveBytes = otherExclusiveBytes;
            ArrayAllocatedEvents = arrayAllocatedEvents;
            ArrayAllocatedElements = arrayAllocatedElements;
            Array4096Events = array4096Events;
            ArrayPooledEvents = arrayPooledEvents;
            ArrayOverMaximumEvents = arrayOverMaximumEvents;
            ArrayPoolExhaustedEvents = arrayPoolExhaustedEvents;
            ArrayOtherReasonEvents = arrayOtherReasonEvents;
        }

        /// <summary>Instrumented site name.</summary>
        public string Site { get; }

        /// <summary>Number of closed scopes.</summary>
        public long Calls { get; }

        /// <summary>Current-thread bytes including nested scopes.</summary>
        public long InclusiveBytes { get; }

        /// <summary>Current-thread bytes excluding measured nested scopes.</summary>
        public long ExclusiveBytes { get; }

        /// <summary>Number of scopes with positive exclusive bytes.</summary>
        public long AllocatingScopes { get; }

        /// <summary>Number of scopes with exactly 32 exclusive bytes.</summary>
        public long Exactly32ByteScopes { get; }

        /// <summary>Number of scopes with exactly 64 exclusive bytes.</summary>
        public long Exactly64ByteScopes { get; }

        /// <summary>Number of scopes with exactly 4120 exclusive bytes.</summary>
        public long Exactly4120ByteScopes { get; }

        /// <summary>Number of positive scopes outside the explicit size buckets.</summary>
        public long OtherAllocatingScopes { get; }

        /// <summary>Exclusive bytes outside the explicit size buckets.</summary>
        public long OtherExclusiveBytes { get; }

        /// <summary>Observed ArrayPool BufferAllocated events.</summary>
        public long ArrayAllocatedEvents { get; }

        /// <summary>Total element count reported by ArrayPool allocation events.</summary>
        public long ArrayAllocatedElements { get; }

        /// <summary>ArrayPool allocation events reporting 4096 elements.</summary>
        public long Array4096Events { get; }

        /// <summary>Allocation events with the pooled-buffer reason.</summary>
        public long ArrayPooledEvents { get; }

        /// <summary>Allocation events with the over-maximum-size reason.</summary>
        public long ArrayOverMaximumEvents { get; }

        /// <summary>Allocation events with the pool-exhausted reason.</summary>
        public long ArrayPoolExhaustedEvents { get; }

        /// <summary>Allocation events with other or unknown reasons.</summary>
        public long ArrayOtherReasonEvents { get; }
    }

    /// <summary>Immutable counters for one closed measurement window.</summary>
    public sealed class Window
    {
        /// <summary>Creates a cold, immutable diagnostic receipt.</summary>
        public Window(int id, long openScopesAtClose, Row[] sites)
        {
            Id = id;
            OpenScopesAtClose = openScopesAtClose;
            Sites = sites;
        }

        /// <summary>Window identifier; zero indicates instrumentation disabled.</summary>
        public int Id { get; }

        /// <summary>Number of active scopes when window entry was closed.</summary>
        public long OpenScopesAtClose { get; }

        /// <summary>Independent counter rows for every instrumented site.</summary>
        public Row[] Sites { get; }
    }

    // Called after the process-wide drained-byte snapshot, never in the counted interval.
    /// <summary>Copies a closed window's counters after the process-byte snapshot.</summary>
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
    /// <summary>Warms and validates nested byte accounting and actual CLR registration signatures before the fixture.</summary>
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

    /// <summary>Validates one observed allocation from a fresh private byte-array pool.</summary>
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
    /// <summary>Records synchronous ArrayPool allocation events in the separate event-only diagnostic arm.</summary>
    public sealed class ArrayListener : EventListener
    {
        /// <inheritdoc/>
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
                EnableEvents(source, EventLevel.Informational);
        }

        /// <inheritdoc/>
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
