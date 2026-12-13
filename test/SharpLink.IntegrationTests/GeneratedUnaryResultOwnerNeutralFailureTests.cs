using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [NotInParallel]
    public async Task NeutralBuilderSurvivesFaultCancellationCodecFailureAndTaskBackedInputs()
    {
        var write = Bind<uint>();
        var done = new TaskCompletionSource<WeakReference[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.TrySetResult(ExerciseNeutralFailures(write)); }
            catch (Exception exception) { done.TrySetException(exception); }
        })
        {
            IsBackground = true
        };
        using (ExecutionContext.SuppressFlow())
            thread.Start();
        var weak = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Require(thread.Join(TimeSpan.FromSeconds(5)), "neutral failure thread exited");
        for (var i = 0; i < 8 && weak.Any(reference => reference.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        Require(weak.All(reference => !reference.IsAlive), "neutral owner retained request references");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ExerciseNeutralFailures(WriteResult<uint> write)
    {
        var ownerType = write.Method.DeclaringType!.GetNestedType("Owner", BindingFlags.NonPublic)!;
        if (ownerType.ContainsGenericParameters)
            ownerType = ownerType.MakeGenericType(typeof(uint));
        var neutralField = ownerType.GetField("s_neutralContext", BindingFlags.Static | BindingFlags.NonPublic)!;
        var slots = (Array)ownerType.GetField("Slots", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var neutral = ExecutionContext.Capture();
        Require(neutral is not null && SpinWait.SpinUntil(
            () => ReferenceEquals(neutralField.GetValue(null), neutral), TimeSpan.FromSeconds(5)), "actual neutral context");
        var ambient = new AsyncLocal<object?>();
        var refs = new List<WeakReference>();
        object? knownOwner = null;
        Task? knownBuilder = null;

        Task Builder(object owner)
        {
            Require(ReadOwnerField(owner, "_builderArmed") is true, "actual builder armed");
            return ((AsyncTaskMethodBuilder)ReadOwnerField(owner, "_builder")!).Task;
        }

        void Returned()
        {
            var owner = slots.Cast<object?>().Single(item => item is not null)!;
            var builder = Builder(owner);
            knownOwner ??= owner;
            knownBuilder ??= builder;
            Require(ReferenceEquals(knownOwner, owner) && ReferenceEquals(knownBuilder, builder) &&
                !builder.IsCompleted, "same live neutral builder reused");
            foreach (var name in new[] { "_codec", "_output", "_context" })
                Require(ReadOwnerField(owner, name) is null, "cleared field: " + name);
            Require(Equals(ReadOwnerField(owner, "_task"), default(ValueTask<uint>)), "cleared original task");
            Require(ReadOwnerField(owner, "_registering") is false, "registration exited");
        }

        void Pending(ValueTask output)
        {
            Require(!output.IsCompleted && knownOwner is not null &&
                !slots.Cast<object?>().Any(item => ReferenceEquals(item, knownOwner)) &&
                ReferenceEquals(Builder(knownOwner!), knownBuilder) &&
                ReadOwnerField(knownOwner!, "_context") is null,
                "same armed neutral owner is rented, not fallback");
        }

        void Call(string outcome)
        {
            var source = new Input<uint>();
            var codec = new NeutralFailureCodec(ambient, outcome == "codec");
            var writer = new ArrayBufferWriter<byte>();
            refs.AddRange([new(source), new(codec), new(writer)]);
            Require(ReferenceEquals(ExecutionContext.Capture(), neutral), "exact neutral request context");
            var result = write(source.ValueTask, codec, writer, false);
            Require(source.Registrations == 1 && source.RegistrationState is Task && !result.IsCompleted,
                "original source registered with builder, not delegate fallback");
            if (knownOwner is not null)
            {
                Pending(result);
                Require(ReferenceEquals(source.RegistrationState, knownBuilder), "same registration state");
            }
            var producer = new object();
            ambient.Value = producer;
            Exception? expected = outcome switch
            {
                "fault" => new InvalidOperationException("neutral-handler-fault"),
                "cancel" => new OperationCanceledException(new CancellationToken(true)),
                _ => null
            };
            if (expected is not null)
                source.Fail(expected);
            else
                source.Complete(17);
            Require(ReferenceEquals(ambient.Value, producer), "producer ambient restored");
            ambient.Value = null;
            Require(result.IsCompleted, "inline producer completed publication");
            Exception? failure = null;
            try { result.GetAwaiter().GetResult(); }
            catch (Exception exception) { failure = exception; }
            Require(source.Consumptions == 1, "one original consumption");
            if (outcome == "success")
                Require(failure is null && codec.Calls == 1 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(writer.WrittenSpan) == 17, "success serialized");
            else if (outcome == "codec")
                Require(failure is InvalidOperationException { Message: "neutral-codec-fault" } &&
                    codec.Calls == 1 && writer.WrittenCount == 0, "codec failure preserved");
            else
                Require(ReferenceEquals(expected, failure) && codec.Calls == 0 && writer.WrittenCount == 0,
                    "original handler fault or cancellation preserved");
            Returned();
            Require(ReferenceEquals(source.RegistrationState, knownBuilder), "actual neutral registration identity");
        }

        void TaskBacked(string outcome)
        {
            var source = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var codec = new NeutralFailureCodec(ambient, false);
            var writer = new ArrayBufferWriter<byte>();
            refs.AddRange([new(source), new(source.Task), new(codec), new(writer)]);
            var input = new ValueTask<uint>(source.Task);
            var result = write(input, codec, writer, false);
            Pending(result);
            Require(Equals(ReadOwnerField(knownOwner!, "_task"), input), "original Task-backed ValueTask retained");
            var finished = result.AsTask();
            if (outcome == "cancel")
                source.SetCanceled(new CancellationToken(true));
            else if (outcome == "fault")
                source.SetException(new InvalidOperationException("task-backed-fault"));
            else
                source.SetResult(23);
            Exception? failure = null;
            try { finished.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (Exception exception) { failure = exception; }
            Require(SpinWait.SpinUntil(() => slots.Cast<object?>().Any(item => ReferenceEquals(item, knownOwner)),
                TimeSpan.FromSeconds(5)), "Task-backed publication and consumption exited");
            if (outcome == "success")
                Require(failure is null && codec.Calls == 1 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(writer.WrittenSpan) == 23, "Task-backed success");
            else if (outcome == "cancel")
                Require(failure is OperationCanceledException && finished.IsCanceled && codec.Calls == 0,
                    "Task-backed cancellation");
            else
                Require(failure is InvalidOperationException { Message: "task-backed-fault" } &&
                    finished.IsFaulted && codec.Calls == 0, "Task-backed fault");
            Returned();
        }

        Call("success");
        for (var i = 0; i < 8; i++)
        {
            foreach (var outcome in new[] { "fault", "cancel", "codec" })
            {
                Call(outcome);
                Call("success");
            }
            foreach (var outcome in new[] { "success", "fault", "cancel" })
            {
                TaskBacked(outcome);
                Call("success");
            }
        }
        return refs.ToArray();
    }

    private sealed class NeutralFailureCodec(AsyncLocal<object?> ambient, bool fail) : IRpcCodec<uint>
    {
        public int Calls { get; private set; }

        public void Serialize(in uint value, IBufferWriter<byte> output)
        {
            Require(ambient.Value is null, "neutral serialization does not inherit producer context");
            Calls++;
            ambient.Value = new object();
            if (fail)
                throw new InvalidOperationException("neutral-codec-fault");
            BinaryPrimitives.WriteUInt32LittleEndian(output.GetSpan(sizeof(uint)), value);
            output.Advance(sizeof(uint));
        }

        public uint Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }
}
