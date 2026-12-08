function Start-RetryClient([string]$Exe,[string[]]$Arguments,[string]$Root,[uint64]$Mask,[string]$LinkFactor='') {
    if ($LinkFactor -and $LinkFactor -notin 'fresh','retain') { throw 'Invalid diagnostic factor' }
    $prior=[Environment]::GetEnvironmentVariable('SL_R05_LINK_FACTOR')
    try {
        [Environment]::SetEnvironmentVariable('SL_R05_LINK_FACTOR',$LinkFactor)
        [WindowsPerfNative]::Launch($Exe,$Arguments,$Root,$Mask)
    } finally {
        [Environment]::SetEnvironmentVariable('SL_R05_LINK_FACTOR',$prior)
    }
}

function Open-RetryPeers([string]$Root, [string]$Output, [uint64]$Mask, [string]$Mode,
    [int]$Groups, [int]$Period, [int]$Windows=0, [switch]$Verify) {
    [void][IO.Directory]::CreateDirectory($Output)
    $exe = Join-Path $Root 'test/SharpLink.LocalAllocation/bin/Release/net10.0/SharpLink.Benchmarks.exe'
    $prefix = 'Local\SharpLinkR05Warm-' + [Guid]::NewGuid().ToString('N') + '-'
    [string[]]$arguments = @($Mode,$Output,$prefix,$Mask.ToString(),$Groups.ToString(),$Period.ToString())
    if ($Windows -gt 0) {
        $arguments += $(if ($Verify) {'scheduled-verify'} else {'scheduled'}),$Windows.ToString()
    } elseif ($Verify) { $arguments += 'verify-only' }
    $pair = [pscustomobject]@{
        Server=$null; Client=$null; Schedule=$null; Complete=$null; Next=0
        Output=$Output; Windows=$Windows; Joined=$false
    }
    try {
        $pair.Server = [WindowsPerfNative]::Launch($exe, (@('server')+$arguments), $Root, $Mask)
        $ready = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath (Join-Path $Output 'port.txt'))) {
            if ($pair.Server.HasExited -or $ready.Elapsed.TotalSeconds -ge 20) { throw "Server not ready: $Output" }
            Start-Sleep -Milliseconds 30
        }
        if ($Windows -gt 0) {
            $pair.Schedule = [Threading.EventWaitHandle]::OpenExisting($prefix+'schedule')
            $pair.Complete = [Threading.EventWaitHandle]::OpenExisting($prefix+'complete')
        }
        $pair.Client = [WindowsPerfNative]::Launch($exe, (@('client')+$arguments), $Root, $Mask)
        return $pair
    } catch {
        Close-RetryPeers $pair
        throw
    }
}

function Close-RetryPeers($Pair) {
    if (!$Pair) { return }
    try { if ($Pair.Client) { $Pair.Client.Dispose() } }
    finally {
        try { if ($Pair.Server) { $Pair.Server.Dispose() } }
        finally {
            if ($Pair.Schedule) { $Pair.Schedule.Dispose() }
            if ($Pair.Complete) { $Pair.Complete.Dispose() }
        }
    }
}

function Join-RetryPeers($Pair, [int]$WaitMs) {
    if (!$Pair.Client.WaitForExit($WaitMs) -or $Pair.Client.ExitCode -ne 0 -or
        !$Pair.Server.WaitForExit(10000) -or $Pair.Server.ExitCode -ne 0) {
        throw "A peer failed to drain: $($Pair.Output)"
    }
    $Pair.Joined = $true
}

function Invoke-RetrySlot($Pair, [int]$Expected, [int]$WaitSeconds=92) {
    if (!$Pair.Schedule -or $Pair.Next -ne $Expected -or $Pair.Joined -or
        $Pair.Client.HasExited -or $Pair.Server.HasExited) {
        throw "Not parked at the expected turn $Expected : $($Pair.Output)"
    }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    if (!$Pair.Schedule.Set()) { throw "Could not release turn $Expected" }
    while (!$Pair.Complete.WaitOne(250)) {
        if ($Pair.Client.HasExited -or $Pair.Server.HasExited -or $watch.Elapsed.TotalSeconds -ge $WaitSeconds) {
            throw "Scheduled turn $Expected did not complete: $($Pair.Output)"
        }
    }
    $Pair.Next++
    if ($Expected -eq $Pair.Windows) { Join-RetryPeers $Pair 12000 }
    [ordered]@{
        Client = Join-Path $Pair.Output "client-$Expected.json"
        Server = Join-Path $Pair.Output "server-$Expected.json"
        Histogram = Join-Path $Pair.Output "latency-$Expected.histogram.bin"
    }
}

function Test-RepeatedRetryPeers([string]$Root, [string]$Output, [uint64]$Mask, [string]$Mode) {
    # A single scheduled correctness turn verifies the exact hosted IPC/drain path.
    # Verify peers emit no allocation, elapsed-time, CPU or histogram data.
    $pair = Open-RetryPeers $Root $Output $Mask $Mode 4 36000 1 -Verify
    try {
        $first = Invoke-RetrySlot $pair 0 30
        $second = Invoke-RetrySlot $pair 1 30
        $final = @{}
        foreach ($files in $first,$second) {
            $client = Get-Content -LiteralPath $files.Client -Raw | ConvertFrom-Json
            $server = Get-Content -LiteralPath $files.Server -Raw | ConvertFrom-Json
            $x = $client.Windows[0]; $y = $server.Windows[0]
            if (!$x.Valid -or !$y.Valid -or $x.Kind -ne 'verify' -or $y.Kind -ne 'verify' -or
                $null -ne $x.Raw -or $null -ne $y.Raw -or $null -ne $x.Audit -or $null -ne $x.Latency -or
                $client.Meta.Runtime -ne '10.0.15' -or $server.Meta.Runtime -ne '10.0.15' -or
                $client.Meta.Mask -ne $Mask -or $server.Meta.Mask -ne $Mask -or
                !$client.Meta.CountingClock -or !$client.Meta.WarmCallerToken -or !$client.Meta.Timed -or
                !$client.Meta.NamedEndpoint -or $client.Meta.PhysicalSession -ne $server.Meta.PhysicalSession -or
                $client.Meta.PhysicalSession -eq [Guid]::Empty.ToString() -or
                $client.Meta.LocalEndPoint -ne $server.Meta.RemoteEndPoint -or
                $server.Meta.LocalEndPoint -ne $client.Meta.RemoteEndPoint -or
                $x.Success -ne 64 -or $y.Expected -ne 64 -or $y.Service.Calls -ne 192 -or
                $y.Service.FailedFirst -ne 128 -or $x.Policy.Calls -ne 128 -or
                $x.Admission.Acquired -ne 192 -or $x.Admission.Reported -ne 192 -or
                $x.Admission.RemoteFailed -ne 128 -or $x.Timers.Armed -ne 128 -or $x.Timers.Fired -ne 128 -or
                ($final.Session -and $final.Session -ne $client.Meta.PhysicalSession)) {
                throw "Functional timer/physical ownership witness failed: $Output"
            }
            $final = @{ Session=$client.Meta.PhysicalSession; RPCsEachTurn=$x.Success; WireAttemptsEachTurn=$y.Service.Calls
                TimerCallbacksEachTurn=$x.Timers.Fired; EndpointReportsEachTurn=$x.Admission.Reported }
        }
        return $final
    }
    finally { Close-RetryPeers $pair }
}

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
    [int]$Windows,[string[]]$Order,[switch]$Verify,[uint64]$ClientMask=$Mask,[System.Collections.IDictionary]$ClientFactors) {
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
            $factor=if($ClientFactors){$ClientFactors[$label]}else{''}
            if($ClientFactors -and $factor -notin 'fresh','retain'){throw "Missing lifetime factor for $label"}
            $lane.Client=Start-RetryClient (Join-Path $root $relative) $clientArgs $root $ClientMask $factor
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
