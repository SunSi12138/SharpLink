using System.Threading.Tasks.Sources;

namespace SharpLink.Runtime;

// One accepted generated input head, with one logical consumer. Cancellation
// releases that consumer; the send pump still owns the frame until physical exit.
internal sealed class InputHeadEmission : IValueTaskSource
{
    private ManualResetValueTaskSourceCore<bool> _ready = new()
    {
        RunContinuationsAsynchronously = true
    };
    private CancellationTokenRegistration _registration;
    private bool _settled;

    internal ValueTask Wait(CancellationToken token)
    {
        // An already settled emission, including a failure, wins before a
        // cancellation registration just as a completed original Task does.
        if (!Volatile.Read(ref _settled))
        {
            var registration = token.UnsafeRegister(
                static (state, canceledToken) => ((InputHeadEmission)state!).Cancel(canceledToken), this);
            lock (this)
            {
                if (!_settled)
                {
                    _registration = registration;
                    return new ValueTask(this, _ready.Version);
                }
            }
            // Emission or cancellation beat the registration handoff.
            registration.Unregister();
        }
        return new ValueTask(this, _ready.Version);
    }

    internal void CompletePhysical(Exception? failure)
    {
        if (!TrySettle(out var registration))
            return; // A late transport error has no detached Task to observe.
        registration.Unregister();
        if (failure is null)
            _ready.SetResult(true);
        else
            _ready.SetException(failure);
    }

    private void Cancel(CancellationToken token)
    {
        if (!TrySettle(out var registration))
            return;
        registration.Unregister();
        _ready.SetException(new TaskCanceledException(null, null, token));
    }

    private bool TrySettle(out CancellationTokenRegistration registration)
    {
        lock (this)
        {
            registration = default;
            if (_settled)
                return false;
            Volatile.Write(ref _settled, true);
            registration = _registration;
            _registration = default;
            return true;
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short version) => _ready.GetStatus(version);
    void IValueTaskSource.GetResult(short version) => _ = _ready.GetResult(version);

    void IValueTaskSource.OnCompleted(
        Action<object?> continuation, object? state, short version, ValueTaskSourceOnCompletedFlags flags)
        => _ready.OnCompleted(continuation, state, version, flags);
}
