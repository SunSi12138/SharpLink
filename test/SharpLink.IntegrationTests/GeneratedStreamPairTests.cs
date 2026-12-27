using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed class GeneratedStreamPairTests
{
    [Test]
    public async Task CompletedPairShouldSubmitBothInputsInOrder()
    {
        var sink = new Sink(Task.CompletedTask, Task.CompletedTask);
        await CreateWriter().WriteAsync(sink, 42, default);
        Ensure(sink.Calls == 2, "Both inputs must be submitted even when the first send completes synchronously.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ACompletedInputShouldLeaveTheOtherSendInCharge(bool leftCompleted)
    {
        var writer = CreateWriter();
        using var cancel = new CancellationTokenSource();
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = leftCompleted
            ? new Sink(Task.CompletedTask, other.Task)
            : new Sink(other.Task, Task.CompletedTask);
        var write = writer.WriteAsync(sink, 42, cancel.Token);
        Ensure(sink.Calls == 2 && !write.IsCompleted, "Both inputs start before waiting for the outstanding send.");
        var failure = ObserveFailureAsync(write);
        cancel.Cancel();
        other.SetCanceled(cancel.Token);
        Ensure(await failure.WaitAsync(TimeSpan.FromSeconds(5)) is OperationCanceledException canceled &&
            canceled.CancellationToken == cancel.Token, "The remaining send owns the cancellation token.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PendingPairShouldDrainBothAndPreferFirstFaultOverCancellation(bool cancelRight)
    {
        var writer = CreateWriter();
        var left = new TaskCompletionSource();
        var right = new TaskCompletionSource();
        var sink = new Sink(left.Task, right.Task);
        var write = writer.WriteAsync(sink, 42, default);
        Ensure(sink.Calls == 2 && !write.IsCompleted, "The second input must not wait for the first.");
        var leftError = new InvalidOperationException("left");
        var rightError = new InvalidOperationException("right");
        if (cancelRight)
            right.SetCanceled();
        else
            right.SetException(rightError);
        Ensure(!write.IsCompleted, "The first terminal must not detach the other input.");
        left.SetException(leftError);
        var actual = await ObserveFailureAsync(write).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(actual, cancelRight ? leftError : rightError), "Unexpected first fault.");
    }

    [Test]
    public async Task TwoCanceledSendsShouldPreserveTheFirstObservedCancellation()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var left = new TaskCompletionSource();
        var right = new TaskCompletionSource();
        var write = CreateWriter().WriteAsync(new Sink(left.Task, right.Task), 42, default);
        first.Cancel();
        right.SetCanceled(first.Token);
        Ensure(!write.IsCompleted, "Canceling the right input must still drain the left.");
        second.Cancel();
        left.SetCanceled(second.Token);
        var actual = await ObserveFailureAsync(write).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(actual is OperationCanceledException canceled && canceled.CancellationToken == first.Token,
            "The first observed cancellation must win even when it comes from the second input.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NullSendTaskShouldRetainWhenAllValidation(bool nullLeft)
    {
        var sink = nullLeft ? new Sink(null!, Task.CompletedTask) : new Sink(Task.CompletedTask, null!);
        var write = CreateWriter().WriteAsync(sink, 42, default);
        Ensure(sink.Calls == 2 && write.IsFaulted, "Validate the pair only after both sends are submitted.");
        var actual = await ObserveFailureAsync(write);
        Ensure(actual.GetType() == typeof(ArgumentException), "A null task must fail as an invalid WhenAll element.");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task SynchronousSendFailureShouldStayOnTheReturnedWrite(int failingInput)
    {
        var expected = new InvalidOperationException("sink");
        var sink = new Sink(Task.CompletedTask, Task.CompletedTask, failingInput, expected);
        var write = CreateWriter().WriteAsync(sink, 42, default);
        Ensure(sink.Calls == failingInput && write.IsFaulted, "A synchronous throw stops launching subsequent inputs.");
        Ensure(ReferenceEquals(await ObserveFailureAsync(write), expected), "The original sink exception must propagate.");
    }

    private static async Task<Exception> ObserveFailureAsync(ValueTask write)
    {
        try
        {
            await write;
        }
        catch (Exception exception)
        {
            return exception;
        }
        throw new InvalidOperationException("Expected the write to fail.");
    }

    private static IRpcClientStreamWriter CreateWriter()
    {
        var type = typeof(INamedSizedInputCreditProbe).Assembly.GetTypes().Single(candidate =>
            candidate.Name.StartsWith("__INamedSizedInputCreditProbe_SharpLinkStreams_", StringComparison.Ordinal) &&
            typeof(IRpcClientStreamWriter).IsAssignableFrom(candidate));
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var empty = AsyncEnumerable.Empty<DirectionalCreditValue>();
        var codec = new DirectionalCreditCodec();
        return (IRpcClientStreamWriter)constructor.Invoke([empty, codec, empty, codec]);
    }

    internal sealed class Sink(Task left, Task right, int throwAt = 0, Exception? error = null) : IRpcClientStreamSink
    {
        internal int Calls { get; private set; }

        public Task SendClientStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, CancellationToken cancellationToken = default)
        {
            Ensure(requestId == 42 && streamId == Calls % 2 + 1, "Stream IDs must follow parameter order.");
            if (++Calls == throwAt)
                throw error!;
            return streamId == 1 ? left : right;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task CollectibleStreamPairShouldUnloadAfterSuspendedWrite()
    {
        var context = ExerciseCollectibleStreamPair();
        await CollectPreparedRegistrationAsync(context, default);
        Ensure(!context.IsAlive, "A completed write must release the collectible plugin.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ExerciseCollectibleStreamPair()
    {
        using var plugin = PluginBundle.Load("stream-pair", loadService: false);
        var type = plugin.ContractAssembly.GetTypes().Single(candidate =>
            candidate.Name.StartsWith("__IDynamicPluginService_SharpLinkStreams_", StringComparison.Ordinal) &&
            typeof(IRpcClientStreamWriter).IsAssignableFrom(candidate) &&
            candidate.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().GetParameters().Length == 4);
        Ensure(type.IsCollectible, "The writer must come from the collectible plugin.");

        // The controlled sink only supplies completion tasks and never touches the streams or codecs.
        var writer = (IRpcClientStreamWriter)Activator.CreateInstance(type)!;
        var left = new TaskCompletionSource();
        var sink = new GeneratedStreamPairTests.Sink(left.Task, Task.CompletedTask);
        var write = writer.WriteAsync(sink, 42, default);
        Ensure(sink.Calls == 2 && !write.IsCompleted, "The collectible writer must actually suspend.");
        left.SetResult();
        write.AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return plugin.Unload();
    }
}
