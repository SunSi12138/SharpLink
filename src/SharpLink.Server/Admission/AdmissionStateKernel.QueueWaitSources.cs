namespace SharpLink.Server;

internal sealed partial class AdmissionStateKernel
{
    private const int RetainedQueueWaitSourceLimit = 16;
    private CancellationTokenSource?[]? _queueWaitSources;
    private int _retainedQueueWaitSources;

    internal CancellationTokenSource RentQueueWaitSource()
    {
        lock (_accountingGate)
        {
            if (_retainedQueueWaitSources != 0)
            {
                int index = --_retainedQueueWaitSources;
                var source = _queueWaitSources![index]!;
                _queueWaitSources[index] = null;
                return source;
            }
        }
        return new CancellationTokenSource();
    }

    internal void ReturnQueueWaitSource(CancellationTokenSource source)
    {
        lock (_accountingGate)
        {
            if (Volatile.Read(ref _disposed) == 0 && _retainedQueueWaitSources < RetainedQueueWaitSourceLimit)
            {
                var sources = _queueWaitSources ??= new CancellationTokenSource?[RetainedQueueWaitSourceLimit];
                sources[_retainedQueueWaitSources++] = source;
                return;
            }
        }
        source.Dispose();
    }

    private void CloseQueueWaitSources()
    {
        CancellationTokenSource?[]? sources;
        lock (_accountingGate)
        {
            sources = _queueWaitSources;
            _queueWaitSources = null;
            _retainedQueueWaitSources = 0;
        }
        if (sources is not null)
        {
            foreach (var source in sources)
                source?.Dispose();
        }
    }
}
