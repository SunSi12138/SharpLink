param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][ValidateSet('A','B')][string]$Arm)
$ErrorActionPreference = 'Stop'

function Update-Once([string]$source, [string]$old, [string]$new) {
    $old = $old.Replace([string][char]13 + [string][char]10, [string][char]10)
    $new = $new.Replace([string][char]13 + [string][char]10, [string][char]10)
    if ([regex]::Matches($source, [regex]::Escape($old)).Count -ne 1) { throw "Timer work anchor changed: $old" }
    return $source.Replace($old, $new)
}

$folder = Join-Path $Root 'src/SharpLink.Runtime'
$leaf = Join-Path $folder 'WakeupSignal.cs'
$s = [IO.File]::ReadAllText($leaf).Replace([string][char]13 + [string][char]10, [string][char]10)
$s = Update-Once $s @'
            if (Interlocked.CompareExchange(ref _timer, timer, null) is not null)
'@ @'
            HostedTimerWork.NoteCreate();
            if (Interlocked.CompareExchange(ref _timer, timer, null) is not null)
'@
$s = Update-Once $s '                _ = timer.Change(_timeout, Timeout.InfiniteTimeSpan);' @'
                if (timer.Change(_timeout, Timeout.InfiniteTimeSpan))
                    HostedTimerWork.NoteStart();
'@
$s = Update-Once $s @'
            Interlocked.Exchange(ref _timer, null)?.Dispose();
        }

        private void Fire()
        {
            _owner.OnDeadline(ArmToken, this);
'@ @'
            var timer = Interlocked.Exchange(ref _timer, null);
            if (timer is not null)
            {
                HostedTimerWork.NoteIdle();
                timer.Dispose();
            }
        }

        private void Fire()
        {
            HostedTimerWork.NoteCallback();
            _owner.OnDeadline(ArmToken, this);
'@
$s = Update-Once $s @'
        if (Interlocked.CompareExchange(ref _state, Idle, arm) != arm)
            return;

        _ = Interlocked.CompareExchange(ref _deadline, null, deadline);
'@ @'
        if (Interlocked.CompareExchange(ref _state, Idle, arm) != arm)
        {
            HostedTimerWork.NoteObsolete();
            return;
        }

        HostedTimerWork.NoteExpiryWin();
        _ = Interlocked.CompareExchange(ref _deadline, null, deadline);
'@
[IO.File]::WriteAllText($leaf, $s)
if ($Arm -eq 'B') {
    $leaf = Join-Path $folder 'WakeupSignal.ReusablePositiveDeadline.cs'
    $s = [IO.File]::ReadAllText($leaf).Replace([string][char]13 + [string][char]10, [string][char]10)
    $s = Update-Once $s @'
                _timer = CreateTimer();
            }
        }

        internal void Start
'@ @'
                _timer = CreateTimer();
            }
            HostedTimerWork.NoteCreate();
        }

        internal void Start
'@
    $s = Update-Once $s '                _timer.Change(delay, Timeout.InfiniteTimeSpan);' @'
                if (_timer.Change(delay, Timeout.InfiniteTimeSpan))
                    HostedTimerWork.NoteStart();
'@
    $s = Update-Once $s '                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);' @'
                HostedTimerWork.NoteIdle();
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
'@
    $s = Update-Once $s @'
        private void Fire()
        {
            long arm;
'@ @'
        private void Fire()
        {
            HostedTimerWork.NoteCallback();
            long arm;
'@
    $s = Update-Once $s @'
                if (arm == Idle || Volatile.Read(ref _owner._state) != arm)
                    return;
'@ @'
                if (arm == Idle || Volatile.Read(ref _owner._state) != arm)
                {
                    HostedTimerWork.NoteObsolete();
                    return;
                }
'@
    $s = Update-Once $s '                    _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);' @'
                    HostedTimerWork.NoteEarlyChange();
                    _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
'@
    $s = Update-Once $s @'
            if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) == arm)
                _owner._pump.Complete(signalled: false);
'@ @'
            if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) == arm)
            {
                HostedTimerWork.NoteExpiryWin();
                _owner._pump.Complete(signalled: false);
            }
            else
                HostedTimerWork.NoteObsolete();
'@
    [IO.File]::WriteAllText($leaf, $s)
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'HostedTimerWork.cs.fixture') -Destination (Join-Path $folder 'HostedTimerWork.cs')
