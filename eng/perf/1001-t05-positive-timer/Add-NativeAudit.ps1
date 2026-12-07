param([Parameter(Mandatory)][string]$Root,[Parameter(Mandatory)][ValidateSet('A','B')][string]$Arm)
$ErrorActionPreference='Stop'
$folder=Join-Path $Root 'src/SharpLink.Runtime'
function Read-Source($name) {
    $nl=[string][char]10
    [IO.File]::ReadAllText((Join-Path $folder $name)).Replace(([string][char]13+$nl),$nl)
}
function Replace-Once([string]$s,[string]$old,[string]$new) {
    $nl=[string][char]10
    $old=$old.Replace(([string][char]13+$nl),$nl)
    $new=$new.Replace(([string][char]13+$nl),$nl)
    if ([regex]::Matches($s,[regex]::Escape($old)).Count -ne 1) {throw "Native audit anchor moved: $old"}
    $s.Replace($old,$new)
}
function Save-Source($name,$s) {[IO.File]::WriteAllText((Join-Path $folder $name),$s)}
if($Arm -eq 'A'){
    $file='WakeupSignal.cs'
    $s=Read-Source $file
    $s=Replace-Once $s @'
        _ = Interlocked.CompareExchange(ref _deadline, null, deadline);
        PublishResult(arm, signalled: false);
'@ @'
        _ = Interlocked.CompareExchange(ref _deadline, null, deadline);
        if ((arm & PumpSourceBit) != 0)
            NativeBatchAudit.StockWin(deadline.AuditMilliseconds, deadline.AuditStart);
        PublishResult(arm, signalled: false);
'@
    $s=Replace-Once $s '        internal long ArmToken { get; }' @'
        internal long ArmToken { get; }
        internal long AuditMilliseconds => _timeout.Ticks / TimeSpan.TicksPerMillisecond;
        private long _auditStart;
        internal long AuditStart => Volatile.Read(ref _auditStart);
'@
    $s=Replace-Once $s '                _ = timer.Change(_timeout, Timeout.InfiniteTimeSpan);' @'
                var auditPositive = (ArmToken & PumpSourceBit) != 0 && AuditMilliseconds > 0;
                if (auditPositive)
                    Volatile.Write(ref _auditStart, System.Diagnostics.Stopwatch.GetTimestamp());
                if (timer.Change(_timeout, Timeout.InfiniteTimeSpan) && auditPositive)
                    NativeBatchAudit.CountInstall();
'@
    Save-Source $file $s
}else{
    $file='WakeupSignal.ReusablePositiveDeadline.cs'
    $s=Read-Source $file
    $s=Replace-Once $s '                _timer.Change(TimeSpan.FromMilliseconds(dueMilliseconds), Timeout.InfiniteTimeSpan);' @'
                NativeBatchAudit.BeforeCandidateChange();
                var auditInstalled = _timer.Change(TimeSpan.FromMilliseconds(dueMilliseconds), Timeout.InfiniteTimeSpan);
                if (auditInstalled)
                    NativeBatchAudit.CountInstall();
                // BCL samples inside Change: this post-read gives an upper bound on actual due.
                NativeBatchAudit.Installed(dueMilliseconds, ReadTimerMilliseconds());
'@
    $s=Replace-Once $s @'
                if (unchecked(ReadTimerMilliseconds() - _earliestDueMilliseconds) < 0)
                    return;
'@ @'
                var observedNativeNow = ReadTimerMilliseconds();
                if (unchecked(observedNativeNow - _earliestDueMilliseconds) < 0)
                {
                    NativeBatchAudit.EarlyDrop();
                    return;
                }
'@
    $s=Replace-Once $s @'
                if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) != arm)
                    return;

                _arm = Idle;
'@ @'
                if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) != arm)
                    return;

                NativeBatchAudit.CandidateWin(observedNativeNow);
                _arm = Idle;
'@
    Save-Source $file $s
}
$file='RpcSession.SendPump.cs'
$s=Read-Source $file
$s=Replace-Once $s @'
                            if (ReferenceEquals(policy, _flushPolicyState.Capture()) &&
                                !woke && remaining <= MaximumTimerDelay)
                            {
                                break;
'@ @'
                            if (woke)
                                NativeBatchAudit.ProducerWake(delay.Ticks >= TimeSpan.TicksPerMillisecond);
                            if (ReferenceEquals(policy, _flushPolicyState.Capture()) &&
                                !woke && remaining <= MaximumTimerDelay)
                            {
                                var auditDueMilliseconds = delay.Ticks / TimeSpan.TicksPerMillisecond;
                                NativeBatchAudit.PumpExpiry(auditDueMilliseconds);
                                auditNativeOneEnded = auditDueMilliseconds == 1;
                                break;
'@
$s=Replace-Once $s @'
                    if (_flushPolicyState.Capture().ExplicitBatchWindowEnabled)
'@ @'
                    var auditNativeOneEnded = false;
                    if (_flushPolicyState.Capture().ExplicitBatchWindowEnabled)
'@
$s=Replace-Once $s @'
                        if (framesReady && (HasProgressFrames() || HasNormalFrames()))
                            continue;
                    }

                    await FlushAndReleaseAsync(pending).ConfigureAwait(false);
'@ @'
                        if (framesReady && (HasProgressFrames() || HasNormalFrames()))
                            continue;
                    }

                    await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                    if (auditNativeOneEnded)
                        NativeBatchAudit.RecordPhysicalFlush();
'@
$s=Replace-Once $s @'
                            await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                            bytesAccumulated = 0;
                            batchStartTimestamp = 0;
'@ @'
                            await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                            if (flushPolicy.FlushSizeThreshold == 1 && frame.Length >= 1)
                                NativeBatchAudit.RecordPhysicalFlush();
                            bytesAccumulated = 0;
                            batchStartTimestamp = 0;
'@
Save-Source $file $s
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NativeBatchAudit.cs.fixture') -Destination (Join-Path $folder 'NativeBatchAudit.cs')
