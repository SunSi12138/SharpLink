using System;
using System.Reflection;
using System.Threading;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Evidence only: use the real system clock/timers, but distinguish the batch
// deadline arm from unrelated connection timers without wrapping each callback.
internal sealed class BatchTimerWitness : TimeProvider
{
    private static readonly Type DeadlineArmType =
        typeof(WakeupSignal).GetNestedType("DeadlineArm", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Batch deadline arm not found.");
    private long _created;

    public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow();
    public override long GetTimestamp() => TimeProvider.System.GetTimestamp();
    public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        if (state?.GetType() == DeadlineArmType)
            Interlocked.Increment(ref _created);
        return timer;
    }

    internal long Created => Volatile.Read(ref _created);
}
