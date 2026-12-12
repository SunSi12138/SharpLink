using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [NotInParallel]
    [Arguments("early")]
    [Arguments("late")]
    [Arguments("race")]
    public async Task OutputContinuationRendezvousConsumesOnceAndReturnsOwner(string schedule)
    {
        var write = Bind<int>(typeof(IGeneratedOwnerPublicationService));
        var ambient = new AsyncLocal<int>();
        for (var i = 0; i < 128; i++)
        {
            ambient.Value = 31; // force identifiable delegate registration on the input
            var input = new Input<int>();
            var codec = new IntCodec(ambient, i % 4 == 3);
            var writer = new ArrayBufferWriter<byte>();
            var value = write(input.ValueTask, codec, writer, false);
            var owner = input.RegisteredOwner;
            var source = (IValueTaskSource)owner;
            var token = ((ManualResetValueTaskSourceCore<bool>)ReadOwnerField(owner, "_completion")!).Version;
            var slots = SlotsOf(owner);
            Require(!value.IsCompleted && source.GetStatus(token) == ValueTaskSourceStatus.Pending,
                "observe the original output pending before any registration");
            Require(!slots.Cast<object?>().Any(item => ReferenceEquals(item, owner)), "rental not retained");
            var witness = new OutputWitness(source, token, ambient);
            var expected = (i % 4) switch
            {
                1 => new InvalidOperationException("output-handler-fault"),
                2 => new OperationCanceledException("output-handler-cancel"),
                _ => (Exception?)null
            };
            void Publish()
            {
                witness.ProducerThread = Environment.CurrentManagedThreadId;
                if (expected is not null)
                    input.Fail(expected);
                else
                    input.Complete(42);
            }

            ambient.Value = 72;
            if (schedule == "late")
            {
                Publish();
                Require(value.IsCompleted && !slots.Cast<object?>().Any(item => ReferenceEquals(item, owner)),
                    "completed but unconsumed output cannot be retained");
                witness.Register(ValueTaskSourceOnCompletedFlags.None);
            }
            else if (schedule == "early")
            {
                witness.Register(ValueTaskSourceOnCompletedFlags.None);
                Require(!witness.Done.Task.IsCompleted, "registration alone does not dispatch");
                Publish();
            }
            else
            {
                var publisher = Task.Run(Publish);
                witness.Register(ValueTaskSourceOnCompletedFlags.None);
                await publisher.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var failure = await witness.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(SpinWait.SpinUntil(() => slots.Cast<object?>().Count(item => ReferenceEquals(item, owner)) == 1,
                TimeSpan.FromSeconds(5)), "both original publication and consumption exited");
            Require(witness.Calls == 1 && input.Registrations == 1 && input.Consumptions == 1,
                "one continuation and one original result consumption");
            Require(!witness.RanInlineDuringRegistration, "late registration must never run inline");
            if (schedule == "early")
                Require(witness.CallbackThread == witness.ProducerThread, "registered context-free consumer stays inline");
            if (schedule == "late")
                Require(witness.SeenAmbient == 0, "late unsafe queue does not flow registration ExecutionContext");
            if (i % 4 == 3)
                Require(failure is InvalidOperationException { Message: "codec-fault" } &&
                    codec.Calls == 1 && writer.WrittenCount == 0, "codec exception preserved");
            else if (expected is not null)
                Require(ReferenceEquals(failure, expected) && codec.Calls == 0 && writer.WrittenCount == 0,
                    "original exception/cancellation preserved");
            else
                Require(failure is null && codec.Calls == 1 &&
                    BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == 42, "exact successful response");
            Require(ambient.Value == 72 && ReadOwnerField(owner, "_outputContinuation") is null &&
                ReadOwnerField(owner, "_outputContinuationState") is null,
                "caller context and retained callback/state cleared");
        }
        ambient.Value = 0;
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OutputContextAndSchedulerFlagsKeepOriginalCoreBehavior(bool late)
    {
        var write = Bind<int>(typeof(IGeneratedOwnerPublicationService));
        var ambient = new AsyncLocal<int>();
        foreach (var flags in new[]
        {
            ValueTaskSourceOnCompletedFlags.FlowExecutionContext,
            ValueTaskSourceOnCompletedFlags.UseSchedulingContext
        })
        {
            ambient.Value = 31;
            var input = new Input<int>();
            var writer = new ArrayBufferWriter<byte>();
            var value = write(input.ValueTask, new IntCodec(ambient, false), writer, false);
            var owner = input.RegisteredOwner;
            var source = (IValueTaskSource)owner;
            var token = ((ManualResetValueTaskSourceCore<bool>)ReadOwnerField(owner, "_completion")!).Version;
            var witness = new OutputWitness(source, token, ambient);
            Require(!value.IsCompleted, "context-bearing output initially pending");
            if (late)
                input.Complete(9);

            ambient.Value = 72;
            var previousContext = SynchronizationContext.Current;
            var scheduler = new RecordingOutputContext();
            if (flags == ValueTaskSourceOnCompletedFlags.UseSchedulingContext)
                SynchronizationContext.SetSynchronizationContext(scheduler);
            try { witness.Register(flags); }
            finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
            ambient.Value = 83;
            if (!late)
                input.Complete(9);
            if (flags == ValueTaskSourceOnCompletedFlags.UseSchedulingContext)
            {
                Require(SpinWait.SpinUntil(() => scheduler.Posts == 1, TimeSpan.FromSeconds(5)),
                    "requested scheduling context receives exactly one post");
                Require(!witness.Done.Task.IsCompleted, "callback not run before scheduler pumps");
                scheduler.Dispatch();
            }
            Require(await witness.Done.Task.WaitAsync(TimeSpan.FromSeconds(5)) is null &&
                input.Consumptions == 1 && witness.Calls == 1, "context-aware output consumed once");
            if (flags == ValueTaskSourceOnCompletedFlags.FlowExecutionContext)
                Require(witness.SeenAmbient == 72, "requested ExecutionContext flow preserved");
            Require(ambient.Value == 83 && BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == 9,
                "producer/consumer context and result preserved");
        }
        ambient.Value = 0;
    }

    private sealed class OutputWitness(IValueTaskSource source, short token, AsyncLocal<int> ambient)
    {
        private static readonly Action<object?> Continue = static state => ((OutputWitness)state!).Run();
        internal readonly TaskCompletionSource<Exception?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _registering;
        private int _registrationThread;
        internal int ProducerThread;
        internal int CallbackThread;
        internal int SeenAmbient;
        internal int Calls;
        internal bool RanInlineDuringRegistration;

        internal void Register(ValueTaskSourceOnCompletedFlags flags)
        {
            _registrationThread = Environment.CurrentManagedThreadId;
            Volatile.Write(ref _registering, 1);
            try { source.OnCompleted(Continue, this, token, flags); }
            finally { Volatile.Write(ref _registering, 0); }
        }

        private void Run()
        {
            Interlocked.Increment(ref Calls);
            CallbackThread = Environment.CurrentManagedThreadId;
            RanInlineDuringRegistration = CallbackThread == _registrationThread && Volatile.Read(ref _registering) != 0;
            SeenAmbient = ambient.Value;
            Exception? failure = null;
            try { source.GetResult(token); }
            catch (Exception error) { failure = error; }
            Done.TrySetResult(failure);
        }
    }

    private sealed class RecordingOutputContext : SynchronizationContext
    {
        private SendOrPostCallback? _callback;
        private object? _state;
        private int _posts;
        internal int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
            Interlocked.Increment(ref _posts);
        }

        internal void Dispatch()
        {
            var callback = _callback!;
            var state = _state;
            _callback = null;
            _state = null;
            callback(state);
        }
    }
}
