namespace SharpLink.Server;

/// <summary>
/// Owns one fresh System timer and the two upstream cancellation links for a
/// queued admission. The caller owns this source until the waiter retires.
/// </summary>
internal sealed class SystemAdmissionQueueCancellation : CancellationTokenSource
{
    private static readonly Action<object?> CancelWait = static state => ((SystemAdmissionQueueCancellation)state!).Cancel();

    private readonly CancellationTokenRegistration _caller;
    private readonly CancellationTokenRegistration _drain;

    internal SystemAdmissionQueueCancellation(
        TimeSpan delay,
        CancellationToken caller,
        CancellationToken drain)
        : base(delay, TimeProvider.System)
    {
        try
        {
            _caller = caller.UnsafeRegister(CancelWait, this);
            _drain = drain.UnsafeRegister(CancelWait, this);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Fence both callback owners before disposing the source they cancel.
            _caller.Dispose();
            _drain.Dispose();
        }
        base.Dispose(disposing);
    }
}
