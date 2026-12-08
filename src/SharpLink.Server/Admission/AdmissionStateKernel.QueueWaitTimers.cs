namespace SharpLink.Server;

internal sealed partial class AdmissionStateKernel
{
    private const int RetainedQueueWaitTimerLimit = 16;
    private AdmissionRateQueueTimer?[]? _queueWaitTimers;
    private int _retainedQueueWaitTimers;

    internal AdmissionRateQueueTimer RentQueueWaitTimer()
    {
        lock (_accountingGate)
        {
            if (_retainedQueueWaitTimers != 0)
            {
                int index = --_retainedQueueWaitTimers;
                var timer = _queueWaitTimers![index]!;
                _queueWaitTimers[index] = null;
                return timer;
            }
        }
        return new AdmissionRateQueueTimer(this);
    }

    internal void ReturnQueueWaitTimer(AdmissionRateQueueTimer timer)
    {
        lock (_accountingGate)
        {
            if (Volatile.Read(ref _disposed) == 0 && _retainedQueueWaitTimers < RetainedQueueWaitTimerLimit)
            {
                var timers = _queueWaitTimers ??= new AdmissionRateQueueTimer?[RetainedQueueWaitTimerLimit];
                timers[_retainedQueueWaitTimers++] = timer;
                return;
            }
        }
        timer.Source.Dispose();
    }

    private void CloseQueueWaitTimers()
    {
        AdmissionRateQueueTimer?[]? timers;
        lock (_accountingGate)
        {
            timers = _queueWaitTimers;
            _queueWaitTimers = null;
            _retainedQueueWaitTimers = 0;
        }
        if (timers is not null)
        {
            foreach (var timer in timers)
                timer?.Source.Dispose();
        }
    }
}
