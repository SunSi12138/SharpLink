using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

internal interface IUnaryResultSource<T> : IValueTaskSource<T>
{
    T Consume(short token, out ExceptionDispatchInfo? failure);
}

internal interface IUnaryInputObserver<T>
{
    void BindFailure(Action callback, IUnaryResultSource<T> source, short token);
}

// Faults and direct cancellation/deadline notifications can offer a private
// receipt. A notification leaves the actual result to claim time. Ordinary
// success and unrecognized registrations always use ValueTask.GetResult.
internal struct UnaryFailureInput<T>
{
    private IUnaryResultSource<T>? _source;
    private short _token;

    internal readonly bool IsBound => _source is not null;

    // ConfiguredValueTaskAwaiter can pass the Action as registration state.
    // Its target is a hint only. A wrapper can forward that very same Action.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Offer(object? state, IUnaryResultSource<T> source, short token)
    {
        if (state is Action { Target: IUnaryInputObserver<T> observer } callback)
            observer.BindFailure(callback, source, token);
    }

    internal void Bind(ValueTask<T> invocation, IUnaryResultSource<T> source, short token)
    {
        if (invocation.Equals(new ValueTask<T>(source, token)))
        {
            _source = source;
            _token = token;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal T Consume(out ExceptionDispatchInfo? failure)
    {
        var source = _source!;
        var token = _token;
        this = default;
        return source.Consume(token, out failure);
    }
}
