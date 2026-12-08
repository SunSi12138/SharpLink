# Count-only companion: verify real serial send suspension without timing it.
$shortRules = [ordered]@{
    PendingMin=0.99; PendingDeltaMax=0.01; DirectMin=0.99
    CensusWindow=4096; Warmup=2048
}

function Measure-PeakPhysical($rows) {
    [long[]]$starts = @($rows | ForEach-Object { if ($_[1] -lt $_[2]) { $_[1] } })
    [long[]]$ends = @($rows | ForEach-Object { if ($_[1] -lt $_[2]) { $_[2] } })
    [Array]::Sort($starts)
    [Array]::Sort($ends)
    $end = 0; $peak = 0
    for ($i=0; $i -lt $starts.Length; $i++) {
        # Half-open interval [enqueue attempt, successful physical flush observed).
        while ($end -lt $i -and $ends[$end] -le $starts[$i]) { $end++ }
        $peak = [Math]::Max($peak, $i + 1 - $end)
    }
    $peak
}

function Read-ShortCensus($peers, [string]$profile, [int]$width, [string]$arm, [string]$name) {
    $folder = $peers.Folder
    $c = Get-Content -Raw -LiteralPath (Join-Path $folder 'client.json') | ConvertFrom-Json
    $s = Get-Content -Raw -LiteralPath (Join-Path $folder 'server.json') | ConvertFrom-Json
    $p = Get-Content -Raw -LiteralPath (Join-Path $folder 'phase-diagnostic.json') | ConvertFrom-Json
    $link = Get-Content -Raw -LiteralPath (Join-Path $folder 'endpoint.txt')
    $windows = 'warmup,census-1,census-2'
    if ($c.Meta.Pid -ne $peers.ClientPid -or $s.Meta.Pid -ne $peers.ServerPid -or
        $c.Meta.Mask -ne $placement.ClientMask -or $s.Meta.Mask -ne $placement.ServerMask -or
        !$c.Meta.PhysicalSession -or [Guid]$c.Meta.PhysicalSession -eq [Guid]::Empty -or
        $c.Meta.PhysicalSession -ne $s.Meta.PhysicalSession -or $c.Meta.Runtime -ne $s.Meta.Runtime -or
        $c.Meta.Frequency -le 0 -or $c.Meta.Frequency -ne $s.Meta.Frequency -or
        ($c.Windows.Kind -join ',') -ne $windows -or ($s.Windows.Kind -join ',') -ne $windows -or
        $null -ne $c.MergedTail -or $p.Outside -ne 0 -or $p.Rows.Count -ne ($shortRules.Warmup + 2*$shortRules.CensusWindow) -or
        $p.Columns -cne 'RequestId,BeforeEnqueue,SuccessfulFlushObserved,CallerAfterWait' -or
        @(@($c.Meta,$s.Meta) | Where-Object {
            $_.Mode -cne $profile -or $_.Transport -cne 'Windows SHM' -or $_.SharedMemoryName -cne $link -or
            $_.Concurrency -ne $width -or $_.Processors -ne $placement.LogicalPerRole -or
            $_.Tiering -ne '0' -or $_.Architecture -cne 'X64' -or $_.Runtime -notlike '10.0.*' -or
            $null -ne $_.BatchMaxLatencyMs
        }).Count) {
        throw "$($name): wrong or incomplete actual SHM census environment"
    }
    $ids=[Collections.Generic.HashSet[long]]::new()
    foreach ($row in $p.Rows) {
        if ($row.Count -ne 4 -or !$ids.Add([long]$row[0]) -or $row[1] -le 0 -or
            $row[2] -lt $row[1] -or $row[3] -lt $row[2]) {
            throw "$($name): incomplete or duplicate observed physical completion"
        }
    }
    $data = @(
        for ($i=0; $i -lt 3; $i++) {
            $left=$c.Windows[$i]; $right=$s.Windows[$i]
            $n=if ($i -eq 0) {$shortRules.Warmup} else {$shortRules.CensusWindow}
            $rows=@($p.Rows | Where-Object { $_[1] -ge $left.Raw.StartQpc -and $_[1] -lt $left.Raw.StopQpc })
            $wait=$left.Waiter
            if ($left.Expected -ne $n -or $right.Expected -ne $n -or $left.Completed -ne $n -or
                $left.Success -ne $n -or $right.Service.Calls -ne $n -or
                $rows.Count -ne $n -or @($rows | Where-Object { $_[3] -gt $left.Raw.StopQpc }).Count -or
                ($i -gt 0 -and $left.Raw.StartQpc -lt $c.Windows[$i-1].Raw.StopQpc) -or
                @(@($left,$right) | Where-Object {
                    !$_.Valid -or !$_.Raw.Initial.Empty -or !$_.Raw.Final.Empty -or
                    !$_.Raw.Initial.SharedMemoryReadWait -or !$_.Raw.Final.SharedMemoryReadWait -or
                    0 -ne $_.Raw.Bytes -or 0 -ne $_.Raw.CpuTicks -or $null -ne $_.Latency
                }).Count -or
                $null -eq $wait -or $wait.Observed -ne $n -or $wait.Pending -lt 0 -or $wait.Pending -gt $n -or
                $wait.OverflowRented -lt 0 -or $wait.Rented -lt $wait.OverflowRented -or $wait.Rented -gt $n -or
                $wait.Settled -ne $wait.Rented -or $wait.OverflowSettled -ne $wait.OverflowRented) {
                throw "$($name): $($left.Kind) missing completion, drain or matching waiter census"
            }
            [pscustomobject]@{
                Window=$left.Kind; Calls=$n; ServerCalls=$right.Service.Calls
                PhysicalPending=$wait.Pending; CallerPending=$left.ClientPending
                Primary=$wait.Rented - $wait.OverflowRented
                Overflow=$wait.OverflowRented; Settled=$wait.Settled; OverflowSettled=$wait.OverflowSettled
                Direct=$wait.Rented; Fallback=$wait.Observed - $wait.Rented
                PeakPhysical=(Measure-PeakPhysical $rows); Drained=$true
            }
        }
    )
    $measured=@($data | Where-Object Window -like 'census-*')
    if ($width -ne 1 -or $profile -ne 'shm-oneway-timed') {
        throw 'Expected only the timed plain OneWay c1 control'
    }
    $ruleMisses=@($measured | Where-Object {
        $_.PeakPhysical -ne 1 -or $_.Overflow -ne 0 -or
        $_.PhysicalPending -lt $shortRules.PendingMin*$_.Calls -or
        $_.CallerPending -lt $shortRules.PendingMin*$_.Calls -or
        $_.Direct -lt $shortRules.DirectMin*$_.Calls
    })
    [pscustomobject]@{
        Cell=$name; Profile=$profile; Arm=$arm; Width=$width; Runtime=$c.Meta.Runtime
        ClientMask=$c.Meta.Mask; ServerMask=$s.Meta.Mask; PhysicalSession=$c.Meta.PhysicalSession
        Exposure=($ruleMisses.Count -eq 0); Windows=$data
    }
}

function Invoke-ShortCell([string]$exe, [string]$profile, [int]$width, [string]$arm, [string]$companionName) {
    $name = if ($companionName) { $companionName } else { "$arm-c$width" }
    $peers=Invoke-Peers $exe $name $profile 'hosted-short-witness'
    $cell=Read-ShortCensus $peers $profile $width $arm $name
    if ($companionName) { $witnesses.Add($cell) } else { $cells.Add($cell) }
    Save-Json "census-$name.json" $cell
    $cell
}

function Compare-Census($a, $b) {
    $same = $a.Profile -ceq $b.Profile -and $a.Runtime -ceq $b.Runtime -and
            $a.ClientMask -eq $b.ClientMask -and $a.ServerMask -eq $b.ServerMask
    for ($i=1; $i -lt 3; $i++) {
        $x=$a.Windows[$i]; $y=$b.Windows[$i]
        [pscustomobject]@{
            Window=$x.Window; Stock=$x; Candidate=$y;
            Comparable=($same -and $a.Exposure -and $b.Exposure -and $x.Calls -eq $y.Calls -and
                [Math]::Abs($x.PhysicalPending-$y.PhysicalPending) -le $shortRules.PendingDeltaMax*$x.Calls -and
                [Math]::Abs($x.CallerPending-$y.CallerPending) -le $shortRules.PendingDeltaMax*$x.Calls -and
                [Math]::Abs($x.Direct-$y.Direct) -le $shortRules.PendingDeltaMax*$x.Calls)
        }
    }
}
