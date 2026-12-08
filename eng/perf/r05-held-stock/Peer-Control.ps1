function Close-RetryBoard($Board) {
    if (!$Board) { return }
    try {
        foreach ($lane in $Board.Lanes.Values) {
            if ($lane.Client) { $lane.Client.Dispose() }
        }
    } finally {
        try { if ($Board.Server) { $Board.Server.Dispose() } }
        finally {
            foreach ($lane in $Board.Lanes.Values) {
                if ($lane.Schedule) { $lane.Schedule.Dispose() }
                if ($lane.Complete) { $lane.Complete.Dispose() }
            }
        }
    }
}

function Wait-RetryFile([string]$Path,$Process,[int]$Seconds) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $Path)) {
        if ($Process.HasExited -or $watch.Elapsed.TotalSeconds -ge $Seconds) {
            throw "Peer exited or did not publish $Path"
        }
        Start-Sleep -Milliseconds 30
    }
}

function Open-RetryBoard([string]$ServerRoot,[System.Collections.IDictionary]$ClientRoots,
    [string]$Output,[uint64]$Mask,[string]$Mode,[int]$Groups,[int]$Period,
    [int]$Windows,[string[]]$Order,[switch]$Verify,[uint64]$ClientMask=$Mask) {
    if (!$Verify -and (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
        throw 'Local crossover entry permits functional verification only.'
    }
    [void][IO.Directory]::CreateDirectory($Output)
    $board = [pscustomobject]@{ Server=$null; Lanes=[ordered]@{}; Order=$Order; Next=0; Joined=$false }
    [string[]]$labels=@($ClientRoots.Keys)
    $prefix='Local\SharpLinkR05Board-'+[Guid]::NewGuid().ToString('N')+'-'
    $modeArg=if ($Verify) {'scheduled-verify'} else {'scheduled'}
    $relative='test/SharpLink.LocalAllocation/bin/Release/net10.0/SharpLink.Benchmarks.exe'
    if ($Order.Count -ne $labels.Count*($Windows+1)) { throw 'Incomplete shared schedule' }
    try {
        foreach ($label in $labels) {
            $board.Lanes[$label] = [pscustomobject]@{
                Output=(Join-Path $Output $label); Prefix="$prefix$label-"
                Client=$null; Schedule=$null; Complete=$null; Next=0
            }
        }
        $config = [ordered]@{
            Lanes=@(foreach ($lane in $board.Lanes.Values) { @{Output=$lane.Output;Prefix=$lane.Prefix} })
            Order=@(foreach ($label in $Order) { [Array]::IndexOf($labels,$label) })
        }
        ConvertTo-Json $config -Depth 4 | Set-Content -LiteralPath (Join-Path $Output 'board.json') -Encoding utf8
        [string[]]$serverArgs=@('server-group',$Mode,$Output,'manifest',$Mask.ToString(),$Groups.ToString(),
            $Period.ToString(),$modeArg,$Windows.ToString())
        $board.Server=[WindowsPerfNative]::Launch((Join-Path $ServerRoot $relative),$serverArgs,$ServerRoot,$Mask)
        foreach ($label in $labels) {
            $lane=$board.Lanes[$label]
            Wait-RetryFile (Join-Path $lane.Output 'port.txt') $board.Server 20
            $lane.Schedule=[Threading.EventWaitHandle]::OpenExisting($lane.Prefix+'schedule')
            $lane.Complete=[Threading.EventWaitHandle]::OpenExisting($lane.Prefix+'complete')
            $root=$ClientRoots[$label]
            [string[]]$clientArgs=@('client',$Mode,$lane.Output,$lane.Prefix,$ClientMask.ToString(),$Groups.ToString(),
                $Period.ToString(),$modeArg,$Windows.ToString())
            $lane.Client=[WindowsPerfNative]::Launch((Join-Path $root $relative),$clientArgs,$root,$ClientMask)
            # Establish independent processes and prepared sessions before the first window.
            Wait-RetryFile (Join-Path $lane.Output 'physical-session.txt') $lane.Client 25
        }
        return $board
    } catch {
        Close-RetryBoard $board
        throw
    }
}

function Invoke-RetryBoardTurn($Board,[string]$Expected,[int]$WaitSeconds=88) {
    if ($Board.Joined -or $Board.Next -ge $Board.Order.Count -or $Board.Order[$Board.Next] -cne $Expected) {
        throw "Wrong shared-listener turn: $Expected"
    }
    $lane=$Board.Lanes[$Expected]
    $index=$lane.Next
    if ($Board.Server.HasExited -or $lane.Client.HasExited -or !$lane.Schedule.Set()) {
        throw "Could not release $Expected/$index"
    }
    $watch=[Diagnostics.Stopwatch]::StartNew()
    while (!$lane.Complete.WaitOne(250)) {
        if ($Board.Server.HasExited -or $lane.Client.HasExited -or $watch.Elapsed.TotalSeconds -ge $WaitSeconds) {
            throw "Shared listener turn did not physically drain: $Expected/$index"
        }
    }
    $Board.Next++
    $lane.Next++
    [ordered]@{
        Client=Join-Path $lane.Output "client-$index.json"
        Server=Join-Path $lane.Output "server-$index.json"
        Histogram=Join-Path $lane.Output "latency-$index.histogram.bin"
    }
}

function Join-RetryBoard($Board) {
    if ($Board.Next -ne $Board.Order.Count) { throw 'Cannot close an incomplete board' }
    foreach ($lane in $Board.Lanes.Values) {
        if (!$lane.Client.WaitForExit(12000) -or $lane.Client.ExitCode -ne 0) {
            throw "Client did not complete cleanly: $($lane.Output)"
        }
    }
    if (!$Board.Server.WaitForExit(12000) -or $Board.Server.ExitCode -ne 0) {
        throw 'The shared server did not complete cleanly'
    }
    $Board.Joined=$true
}
