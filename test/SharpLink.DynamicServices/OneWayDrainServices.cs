using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

public abstract class OneWayDrainService : IAsyncDisposable
{
    private static TaskCompletionSource _handlerEntered = NewSignal();
    private static TaskCompletionSource _handlerRelease = NewSignal();
    private static Task _handlerTask = Task.CompletedTask;
    private static int _disposed;
    public static Task HandlerEntered => _handlerEntered.Task;
    public static Task HandlerTask => Volatile.Read(ref _handlerTask);
    public static int Disposed => Volatile.Read(ref _disposed);
    public static string Outcome { get; set; } = "success";
    public static void Reset()
    {
        _handlerEntered = NewSignal();
        _handlerRelease = NewSignal();
        _handlerTask = Task.CompletedTask;
        Volatile.Write(ref _disposed, 0);
        Outcome = "success";
    }
    public static void ReleaseHandler() => _handlerRelease.TrySetResult();
    public ValueTask NotifyStreamAsync(IAsyncEnumerable<DrainItem> values, CancellationToken cancellationToken)
        => ReceiveStreamAsync(values, cancellationToken);
    public ValueTask ReceiveStreamAsync(IAsyncEnumerable<DrainItem> values, CancellationToken cancellationToken)
        => PublishHandler(AwaitDecodeAsync());
    public ValueTask NotifyAsync(CancellationToken cancellationToken)
        => PublishHandler(AwaitReleaseAsync());

    private static ValueTask PublishHandler(Task task)
    {
        // The test reads HandlerTask as soon as it observes HandlerEntered.
        Volatile.Write(ref _handlerTask, task);
        _handlerEntered.TrySetResult();
        return new ValueTask(task);
    }
    private static async Task AwaitDecodeAsync()
    {
        await DrainItemCodec.DecodeEntered.ConfigureAwait(false);
        if (Outcome == "throw")
            throw new InvalidOperationException("DYNAMIC_INPUT_HANDLER_FAILURE");
        if (Outcome == "cancel")
            throw new OperationCanceledException("DYNAMIC_INPUT_HANDLER_CANCELLED");
    }
    private static async Task AwaitReleaseAsync()
    {
        await _handlerRelease.Task.ConfigureAwait(false);
    }
    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[RpcService]
public sealed class OneWayDrainSingletonService : OneWayDrainService, IOneWayDrainSingleton;

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class OneWayDrainCallService : OneWayDrainService, IOneWayDrainCall;
