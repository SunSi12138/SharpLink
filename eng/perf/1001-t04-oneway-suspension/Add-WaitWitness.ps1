param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][ValidateSet('A','B')][string]$Arm)
$ErrorActionPreference='Stop'
$utf8=[Text.UTF8Encoding]::new($false)
$lf=[string][char]10
$crlf=[string][char]13+$lf
function Inject([string]$relative,[string]$marker,[string]$insert) {
    $file=Join-Path $Root $relative
    $raw=[IO.File]::ReadAllText($file)
    $nl=if($raw.Contains($crlf)){$crlf}else{$lf}
    $text=$raw.Replace($crlf,$lf)
    $mark=$marker.Replace($crlf,$lf)
    if([regex]::Matches($text,[regex]::Escape($mark)).Count -ne 1){throw "Witness marker drift at $relative"}
    [IO.File]::WriteAllText($file,$text.Replace($mark,$insert.Replace($crlf,$lf)).Replace($lf,$nl),$utf8)
}

# Both measured arms install the same witnesses. No Task is created, converted,
# or awaited for observation. Ready status and actual continuation registration
# are distinct, and the direct slot's GetResult and pump receipt count separately.
Inject 'src/SharpLink.Client/ClientConnection.cs' '    private int _auxiliaryActiveCallCount;' @'
    private int _auxiliaryActiveCallCount;
    private long _experimentOneWayObserved;
    private long _experimentOneWayPending;
    private long _experimentOneWayDirect;

    internal void RecordExperimentPlainWait(bool physicallyPending, bool direct)
    {
        Interlocked.Increment(ref _experimentOneWayObserved);
        if (direct)
            Interlocked.Increment(ref _experimentOneWayDirect);
        if (physicallyPending)
            Interlocked.Increment(ref _experimentOneWayPending);
    }

    internal (long Observed, long Pending, long Rented, long Settled, long Direct, long Consumed, long Registered) CaptureExperimentPlainWait()
    {
        var sink = Volatile.Read(ref _oneWayDeadlineWaiter);
        return (Volatile.Read(ref _experimentOneWayObserved),
            Volatile.Read(ref _experimentOneWayPending),
            sink?.ExperimentRents ?? 0, sink?.ExperimentSettled ?? 0,
            Volatile.Read(ref _experimentOneWayDirect),
            sink?.ExperimentConsumed ?? 0, sink?.ExperimentRegistered ?? 0);
    }
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' '    private bool _closed;' @'
    private bool _closed;
    private long _experimentRents;
    private long _experimentSettled;
    private long _experimentConsumed;
    private long _experimentRegistered;
    internal long ExperimentRents => Volatile.Read(ref _experimentRents);
    internal long ExperimentSettled => Volatile.Read(ref _experimentSettled);
    internal long ExperimentConsumed => Volatile.Read(ref _experimentConsumed);
    internal long ExperimentRegistered => Volatile.Read(ref _experimentRegistered);
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' @'
            _deadline = deadline;
            return true;
'@ @'
            _deadline = deadline;
            _experimentRents++;
            return true;
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' @'
            _emissionObserved = true;
            if (!_published && !_resultConsumed)
'@ @'
            _emissionObserved = true;
            _experimentSettled++;
            if (!_published && !_resultConsumed)
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' @'
                _resultConsumed = true;
                ReleaseIfFinished();
'@ @'
                _resultConsumed = true;
                _experimentConsumed++;
                ReleaseIfFinished();
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' @'
        => _result.OnCompleted(continuation, state, token, flags);
'@ @'
    {
        Interlocked.Increment(ref _experimentRegistered);
        _result.OnCompleted(continuation, state, token, flags);
    }
'@
Inject 'src/SharpLink.Client/SharpLinkClient.Invokers.cs' @'
                            : new ValueTask(emissionTask!.WaitAsync(remaining, _runtimeContext.TimeProvider));
                        await wait.ConfigureAwait(false);
'@ @'
                            : new ValueTask(emissionTask!.WaitAsync(remaining, _runtimeContext.TimeProvider));
                        connection.RecordExperimentPlainWait(waiter is not null && !wait.IsCompleted, waiter is not null);
                        await wait.ConfigureAwait(false);
'@
