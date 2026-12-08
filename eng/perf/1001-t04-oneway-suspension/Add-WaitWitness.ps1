param([Parameter(Mandatory)][string]$Root,[Parameter(Mandatory)][ValidateSet('A','B','C')][string]$Arm)
$ErrorActionPreference='Stop'
$lf=[string][char]10
$crlf=[string][char]13+$lf
function Inject([string]$Path,[string]$Old,[string]$New) {
    $p=Join-Path $Root $Path
    $raw=[IO.File]::ReadAllText($p)
    $nl=if($raw.Contains($crlf)){$crlf}else{$lf}
    $s=$raw.Replace($crlf,$lf)
    $key=$Old.Replace($crlf,$lf)
    if([regex]::Matches($s,[regex]::Escape($key)).Count -ne 1) { throw "Wrong marker $Path" }
    [IO.File]::WriteAllText($p,$s.Replace($key,$New.Replace($crlf,$lf)).Replace($lf,$nl))
}
# #1135's bounded overflow exists in both exact product trees.
$extra='Volatile.Read(ref _oneWayDeadlineOverflow)?.CaptureExperimentCounts() ?? default'
Inject 'src/SharpLink.Client/ClientConnection.cs' '    private int _auxiliaryActiveCallCount;' @"
    private int _auxiliaryActiveCallCount;
    private long _experimentObserved, _experimentPending;
    internal void RecordExperimentPlainWait(bool pending)
    {
        Interlocked.Increment(ref _experimentObserved);
        if (pending)
            Interlocked.Increment(ref _experimentPending);
    }

    internal (long Observed, long Pending, long Rented, long Settled, long OverflowRented, long OverflowSettled) CaptureExperimentPlainWait()
    {
        var primary = Volatile.Read(ref _oneWayDeadlineWaiter)?.ExperimentCounts ?? default;
        (long Rented, long Settled) extra = $extra;
        return (Volatile.Read(ref _experimentObserved), Volatile.Read(ref _experimentPending),
            primary.Rented + extra.Rented, primary.Settled + extra.Settled, extra.Rented, extra.Settled);
    }
"@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' '    private bool _closed;' @'
    private bool _closed;
    private long _experimentRents, _experimentSettled;
    internal bool ExperimentPhysicallyPending => !Volatile.Read(ref _emissionObserved);
    internal (long Rented, long Settled) ExperimentCounts =>
        (Volatile.Read(ref _experimentRents), Volatile.Read(ref _experimentSettled));
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' '            _deadline = deadline;' @'
            _experimentRents++;
            _deadline = deadline;
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineWaiter.cs' @'
    void IFrameFlushCompletion.Complete(Exception? exception)
    {
        lock (_gate)
        {
'@ @'
    void IFrameFlushCompletion.Complete(Exception? exception)
    {
        lock (_gate)
        {
            _experimentSettled++;
'@
Inject 'src/SharpLink.Client/PlainOneWayDeadlineOverflow.cs' '    private void Release(int bit)' @'
    internal (long Rented, long Settled) CaptureExperimentCounts()
    {
        long rented = 0, settled = 0;
        for (var i = 0; i < _slots.Length; i++)
        {
            var counts = Volatile.Read(ref _slots[i])?.ExperimentCounts ?? default;
            rented += counts.Rented;
            settled += counts.Settled;
        }
        return (rented, settled);
    }

    private void Release(int bit)
'@
Inject 'src/SharpLink.Client/SharpLinkClient.Invokers.cs' @'
                    try
                    {
                        var wait = waiter is not null
'@ @'
                    connection.RecordExperimentPlainWait(
                        waiter?.ExperimentPhysicallyPending ?? !emissionTask!.IsCompleted);
                    try
                    {
                        var wait = waiter is not null
'@

# Non-scored diagnostics shared by both arms; matching timestamps come from the
# client process and the physical flush completion before signalling its waiter.
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'T04QueuePhaseWitness.cs.fixture') -Destination (Join-Path $Root 'src/SharpLink.Runtime/T04QueuePhaseWitness.cs')
Inject 'src/SharpLink.Runtime/RpcSession.OutboundPublication.cs' '        var result = pump.TryEnqueue(frame);' @'
        if (observeEmission)
            T04QueuePhaseWitness.BeforeEnqueue(packet.WrittenSpan);
        var result = pump.TryEnqueue(frame);
'@
Inject 'src/SharpLink.Runtime/RpcSession.SendPump.cs' '            // Capture the identity before returning the writer: returning a pooled writer' @'
            if (exception is null && completeFlushWaiter && frame.HasEmissionObservation)
                T04QueuePhaseWitness.AfterSuccessfulFlush(frame.Memory.Span);
            // Capture the identity before returning the writer: returning a pooled writer
'@
Inject 'src/SharpLink.Client/SharpLinkClient.Invokers.cs' @'
                            : new ValueTask(emissionTask!.WaitAsync(remaining, _runtimeContext.TimeProvider));
                        await wait.ConfigureAwait(false);
'@ @'
                            : new ValueTask(emissionTask!.WaitAsync(remaining, _runtimeContext.TimeProvider));
                        await wait.ConfigureAwait(false);
                        T04QueuePhaseWitness.AfterWait(requestId);
'@
