using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

// Installed only after shape filtering; this internal adapter never enters message registration.
internal sealed class UnaryRequestGroup(UnaryInterceptorStage[] hooks) : ClosedUnaryInterceptorStage(null, null)
{
    private readonly UnaryInterceptorStage[] _hooks = hooks;

    internal override ValueTask<TResponse> Invoke<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
        SharpLinkUnaryNext<TRequest, TResponse> next)
        => EnterAfterTransform(0, _hooks[0].TransformRequest(request, context), context, next);

    private ValueTask<TResponse> EnterAfterTransform<TRequest, TResponse>(int index, TRequest request,
        SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
    {
        if (++index == _hooks.Length)
            return next.InvokeAsync(request);
        var launch = new Launch<TRequest, TResponse>(this, index, request, context, next);
        AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref launch);
        return launch.Result;
    }

    private struct Launch<TRequest, TResponse>(UnaryRequestGroup group, int index, TRequest request,
        SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next) : IAsyncStateMachine
    {
        internal ValueTask<TResponse> Result;

        public void MoveNext()
        {
            try
            {
                context.EnsureProgress();
                var pending = group.EnterAfterTransform(index, group._hooks[index].TransformRequest(request, context),
                    context, next);
                Result = pending.IsCompleted
                    ? ValueTask.FromResult(pending.GetAwaiter().GetResult())
                    : next.CanPoolLogicalObservations ? ObservePooledAsync(pending) : ObserveAsync(pending);
            }
            catch (Exception error)
            {
                Result = ValueTask.FromException<TResponse>(error);
            }
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> ObservePooledAsync<TResponse>(ValueTask<TResponse> result)
        => await new PendingObservation<TResponse>(result);

    private static async ValueTask<TResponse> ObserveAsync<TResponse>(ValueTask<TResponse> result)
        => await new PendingObservation<TResponse>(result);
    // After the caller has observed Pending, the ordinary receipt always registers,
    // even if completion wins the race before registration. Keep that boundary.
    private readonly struct PendingObservation<TResponse>(ValueTask<TResponse> result)
    {
        public Awaiter GetAwaiter() => new(result.ConfigureAwait(false).GetAwaiter());

        public readonly struct Awaiter(
            ConfiguredValueTaskAwaitable<TResponse>.ConfiguredValueTaskAwaiter inner) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => false;
            public TResponse GetResult() => inner.GetResult();
            public void OnCompleted(Action continuation) => inner.OnCompleted(continuation);
            public void UnsafeOnCompleted(Action continuation) => inner.UnsafeOnCompleted(continuation);
        }
    }
}
