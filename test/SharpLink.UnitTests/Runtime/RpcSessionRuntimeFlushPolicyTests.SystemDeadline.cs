using System.IO.Pipelines;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed partial class RpcSessionRuntimeFlushPolicyTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LatencyIncreaseShouldIgnoreParkedSystemDeadline(bool switchToFlushEveryFrame)
    {
        var clock = TimeProvider.System;
        var initial = RpcSessionFlushOptions.Create(16 * 1024, TimeSpan.FromMilliseconds(1));
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var owner = CompressionSendPolicyState.CreateInitial(new SharpLinkCompressionSendPolicy());
        var policy = owner.GetOrCreateSessionFlushPolicyState(initial, context.PerformanceProfile);
        var input = new Pipe();
        var output = new SendPumpPooledFlushTests.ControlledFlushWriter(asynchronousContinuations: true);
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport("system-deadline-rearm",
            input.Reader, output, new RpcSessionCreationOptions(RpcSessionRole.Client, context, initial, owner));
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            // Warm the timed loop before trying to intercept a System sub-millisecond arm.
            output.Arm();
            session.SendPacket(SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 1));
            await output.Registered.WaitAsync(timeout);
            output.Succeed();
            await WaitUntilAsync(() => session.HasPendingSendPumpIdleWait);

            var pump = Field(typeof(RpcSession), "_pump").GetValue(session)!;
            var wakeup = (WakeupSignal)Field(pump.GetType(), "_wakeup").GetValue(pump)!;
            var parked = HoldImmediateWork(wakeup);
            var deadlineField = Field(typeof(WakeupSignal), "_deadline");
            var stateField = Field(typeof(WakeupSignal), "_state");
            var source = Field(typeof(WakeupSignal), "_pump").GetValue(wakeup)!;
            var registered = source.GetType().GetProperty("IsRegistered", PrivateInstance)!;

            SendPumpPooledFlushTests.CountingFrame frame;
            long sentAt;
            int flushesBefore;
            // A host can preempt the pump for the entire one-ms window. Such a frame
            // already flushed without an arm; only repeat setup, never the race assertion.
            for (var setup = 0; ; setup++)
            {
                Ensure(setup < 16, "no System zero-due arm was observed in 16 warm frames");
                output.Arm();
                flushesBefore = output.FlushCount;
                frame = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: (ulong)(2 + setup));
                sentAt = clock.GetTimestamp();
                session.SendPacket(frame);

                if (await Task.WhenAny(parked, output.Registered).WaitAsync(timeout) == parked)
                    break;

                output.Succeed();
                await WaitUntilAsync(() => session.HasPendingSendPumpIdleWait);
                Ensure(frame.ReturnCount == 1, "the setup frame must return exactly once");
            }

            var (oldWork, parkedAt) = await parked;
            Ensure(deadlineField.GetValue(wakeup) is null && !output.Registered.IsCompleted,
                "the retained work must be from the System shortcut, not a timer arm");
            // Give old and new batch origins a measurable separation. Timer/flush
            // assertions below use actual arm and transport rendezvous.
            await Task.Delay(TimeSpan.FromMilliseconds(80));
            var beforePublish = clock.GetTimestamp();
            var extended = TimeSpan.FromSeconds(30);
            Ensure(policy.Publish(initial.FlushSizeThreshold, extended), "latency increase must publish");

            object? replacement = null;
            await WaitUntilAsync(() =>
            {
                replacement = deadlineField.GetValue(wakeup);
                // Registration on the new source happens after DeadlineArm.Start returns.
                return replacement is not null && (bool)registered.GetValue(source)!;
            });
            var installedAt = clock.GetTimestamp();
            var due = (TimeSpan)Field(replacement!.GetType(), "_timeout").GetValue(replacement)!;
            var batchAge = extended - due;
            var rounding = TimeSpan.FromTicks(2);
            Ensure(batchAge + rounding >= clock.GetElapsedTime(parkedAt, beforePublish) &&
                   batchAge - rounding <= clock.GetElapsedTime(sentAt, installedAt),
                "the new due time must subtract elapsed time since the first frame, not reset the batch start");

            var newToken = stateField.GetValue(wakeup);
            oldWork.Execute();
            Ensure(Equals(stateField.GetValue(wakeup), newToken) &&
                   ReferenceEquals(deadlineField.GetValue(wakeup), replacement) &&
                   Field(replacement.GetType(), "_timer").GetValue(replacement) is not null,
                "releasing the old queued work must leave the installed timer and its wait intact");
            Ensure(output.FlushCount == flushesBefore && frame.ReturnCount == 0,
                "old deadline work must not flush or return a retained frame");

            if (switchToFlushEveryFrame)
                PublishFlushEveryFrame(policy);
            else
                replacement.GetType().GetMethod("Fire", PrivateInstance)!.Invoke(replacement, null);

            await output.Registered.WaitAsync(timeout);
            Ensure(output.FlushCount == flushesBefore + 1 && frame.ReturnCount == 0,
                "only the selected timer or policy wake can start one flush; it still owns the frame");
            output.Succeed();
            await WaitUntilAsync(() => session.HasPendingSendPumpIdleWait);
            Ensure(output.FlushCount == flushesBefore + 1 && frame.ReturnCount == 1 &&
                   session.QueuedSendBytes == 0 && deadlineField.GetValue(wakeup) is null &&
                   Field(replacement.GetType(), "_timer").GetValue(replacement) is null,
                "flush completion must release the frame, its queue bytes, and the replacement timer exactly once");
        }
        finally
        {
            output.Abort();
            await session.DisposeAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private static Task<(IThreadPoolWorkItem Work, long Timestamp)> HoldImmediateWork(WakeupSignal wakeup)
    {
        var parked = new TaskCompletionSource<(IThreadPoolWorkItem, long)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Action<IThreadPoolWorkItem> hold = work => parked.TrySetResult((work, TimeProvider.System.GetTimestamp()));
        // Bind the existing enqueue seam to the live pump's WakeupSignal without
        // adding another test branch to timer scheduling.
        var field = Field(typeof(WakeupSignal), "_immediatePumpDeadline");
        var item = Activator.CreateInstance(field.FieldType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [wakeup, hold], null);
        field.SetValue(wakeup, item);
        return parked.Task;
    }

    private static void PublishFlushEveryFrame(RpcSessionFlushPolicyState policy)
    {
        var previous = policy.Capture();
        // The public runtime update always creates a timed policy. Exercise the
        // internal flag on a live pump while keeping threshold and latency fixed.
        Field(typeof(RpcSessionFlushPolicyState), "_current").SetValue(policy,
            new RpcSessionFlushPolicyGeneration(previous.Generation + 1, previous.FlushSizeThreshold,
                previous.MaxLatency, previous.ExplicitBatchWindowEnabled, flushEveryFrame: true));
        ((Action)Field(typeof(RpcSessionFlushPolicyState), "_changed").GetValue(policy)!).Invoke();
    }

    private static FieldInfo Field(Type type, string name)
        => type.GetField(name, PrivateInstance) ?? throw new InvalidOperationException($"Missing {type.Name}.{name}");
}
