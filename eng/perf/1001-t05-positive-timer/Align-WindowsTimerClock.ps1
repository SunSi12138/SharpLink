param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
$path = Join-Path $Root 'src/SharpLink.Runtime/WakeupSignal.ReusablePositiveDeadline.cs'
$txt = [IO.File]::ReadAllText($path)
function Update-Once([string]$s, [string]$old, [string]$new) {
    $nl = [string][char]10
    $old = $old.Replace(([string][char]13 + $nl), $nl)
    $new = $new.Replace(([string][char]13 + $nl), $nl)
    if ([regex]::Matches($s, [regex]::Escape($old)).Count -ne 1) { throw "Unexpected timer clock anchor: $old" }
    $s.Replace($old, $new)
}
$txt = Update-Once $txt 'using System.Threading;' @'
using System.Runtime.InteropServices;
using System.Threading;
'@
$txt = Update-Once $txt '        private readonly long _frequency;' ''
$txt = Update-Once $txt '            _frequency = timeProvider.TimestampFrequency;' ''
$txt = Update-Once $txt @'
                var effectiveDelay = TimeSpan.FromMilliseconds(delay.Ticks / TimeSpan.TicksPerMillisecond);
                _notBefore = SharpLinkTime.AddDuration(_clock.GetTimestamp(), effectiveDelay, _frequency);
                _arm = arm;
                if (_timer.Change(delay, Timeout.InfiniteTimeSpan))
                    HostedTimerWork.NoteStart();
'@ @'
                long dueMs = delay.Ticks / TimeSpan.TicksPerMillisecond;
                _arm = arm;
                if (_timer.Change(delay, Timeout.InfiniteTimeSpan))
                    HostedTimerWork.NoteStart();
                // Take the conservative side of the same millisecond clock used by
                // .NET 10's Windows TimerQueue. A queued older callback cannot expire
                // this new arm before its own native millisecond due point.
                _notBefore = WindowsQueueMilliseconds() + dueMs;
'@
$txt = Update-Once $txt 'unchecked(_notBefore - _clock.GetTimestamp())' 'unchecked(_notBefore - WindowsQueueMilliseconds())'
$txt = Update-Once $txt @'
                    var milliseconds = Math.Ceiling(remaining * 1_000d / _frequency);
                    HostedTimerWork.NoteEarlyChange();
                    _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
'@ @'
                    HostedTimerWork.NoteEarlyChange();
                    _timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
'@
$txt = Update-Once $txt '    private sealed class ReusablePositiveDeadline : IDisposable' @'
    private static long WindowsQueueMilliseconds()
    {
        _ = QueryUnbiasedInterruptTime(out ulong time100ns);
        return (long)(time100ns / 10_000);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int QueryUnbiasedInterruptTime(out ulong time100ns);

    private sealed class ReusablePositiveDeadline : IDisposable
'@
[IO.File]::WriteAllText($path, $txt)
