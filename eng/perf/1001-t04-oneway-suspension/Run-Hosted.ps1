[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('T04')][string]$Lane,
    [switch]$PrepareOnly,
    [string]$OutputBase
)
$ErrorActionPreference = 'Stop'
$hosted = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted' -and $env:RUNNER_OS -eq 'Windows'
if (!$hosted -and !$PrepareOnly) { throw 'Timed peer roles may only run on a GitHub-hosted Windows runner.' }
if (!$OutputBase) { $OutputBase = $env:RUNNER_TEMP }
if (!$OutputBase) { throw 'Set a separate output root for any local build-only check.' }
$category = 'suspension-current'
$root = Join-Path $OutputBase "transport-oneway-$category-$Lane"
if (Test-Path -LiteralPath $root) { throw "Preserve existing receipts: $root" }
$receipts = Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)

$base = '6b4a77e452b3c235142b6f145a0dd25bb3d26cc7'
$candidate = 'f3d32580c3e2fb2804bac93d84ba36649be364c7'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$archiveA = Join-Path $root 'stock.tar'
$archiveB = Join-Path $root 'candidate.tar'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$spec = @{ Profile='shm-oneway-timed'; Fixture='SharpLink.OneWayAllocation'; N=524288; Tail=262144; Warm=262144; C=1 }
$limits = [ordered]@{ MinQpsRatio=0.97; MaxCpuRatio=1.03; MaxTailRatio=1.10; MinSavingBPerRpc=8.0 }
$cells = [Collections.Generic.List[object]]::new()
$paired = @()
$witnesses = [Collections.Generic.List[object]]::new()
$envelope = $null
$aa = $null
$decision = 'INCOMPLETE'
$failure = $null

function Save-Json($name, $value) {
    ConvertTo-Json -InputObject $value -Depth 19 | Set-Content -LiteralPath (Join-Path $receipts $name) -Encoding utf8
}

function Build-Arm([string]$arm, [bool]$witness=$false) {
    $label = if($witness){ $arm+'-witness' } else { $arm }
    $path = Join-Path $root $label
    [void][IO.Directory]::CreateDirectory($path)
    $archive = if ($arm -eq "A") { $archiveA } else { $archiveB }
    tar.exe -xf $archive -C $path
    if ($LASTEXITCODE -ne 0) { throw "Unable to expand stock for $arm" }
    $fixture = "test\$($spec.Fixture)"
    Copy-Item -LiteralPath (Join-Path $repo $fixture) -Destination (Join-Path $path 'test') -Recurse
    Push-Location $path
    try {
        if ($witness) { & (Join-Path $PSScriptRoot 'Add-WaitWitness.ps1') -Root $path -Arm $arm }
        dotnet build (Join-Path $fixture "$($spec.Fixture).csproj") -c Release --disable-build-servers -m:4 --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "build-$label.log") | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "Build $arm failed" }
        $exe = Join-Path $path "$fixture\bin\Release\net10.0\SharpLink.Benchmarks.exe"
        return $exe
    } finally { Pop-Location }
}

function Start-Peer([string]$exe, [string]$role, [string]$folder, [string]$prefix, [string]$profile, [string]$mode) {
    [uint64]$mask = if($role -ceq 'server'){ $placement.ServerMask } else { $placement.ClientMask }
    return [WindowsPerfNative]::Launch($exe, [string[]]@($role,$profile,$folder,$prefix,[string]$mask,$mode), $folder, $mask)
}

function Dispose-Peer($peer) {
    if ($null -ne $peer) { $peer.Dispose() }
}

function Invoke-Peers([string]$exe, [string]$name, [string]$profile, [string]$mode) {
    $folder = Join-Path $receipts $name
    [void][IO.Directory]::CreateDirectory($folder)
    $prefix = 'Local\SharpLinkHostedTransport-' + [guid]::NewGuid().ToString('N') + '-'
    $s = $null; $c = $null
    try {
        $s = Start-Peer $exe server $folder $prefix $profile $mode
        $serverAffinity=Read-LaunchedPeerAffinity $s $placement.ServerMask
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(25)
        while (!(Test-Path -LiteralPath (Join-Path $folder 'endpoint.txt'))) {
            if ($s.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline) { throw "$name server did not become ready" }
            Start-Sleep -Milliseconds 35
        }
        $c = Start-Peer $exe client $folder $prefix $profile $mode
        $clientAffinity=Read-LaunchedPeerAffinity $c $placement.ClientMask
        [ordered]@{Client=$clientAffinity;Server=$serverAffinity}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $folder 'process-affinity.json') -Encoding utf8
        if (!$c.WaitForExit(220000) -or $c.ExitCode -ne 0) { throw "$name client failed" }
        if (!$s.WaitForExit(15000) -or $s.ExitCode -ne 0) { throw "$name server did not drain and exit" }
        $cp = $c.Pid; $sp = $s.Pid
    } finally {
        try { Dispose-Peer $c } finally { Dispose-Peer $s }
    }
    [pscustomobject]@{ Folder=$folder; ClientPid=$cp; ServerPid=$sp }
}

function Invoke-Cell([string]$exe, [string]$name, [string]$arm) {
    $windowN = $spec.N
    $tailN = $spec.Tail
    $peers = Invoke-Peers $exe $name $spec.Profile 'hosted-formal'
    $folder = $peers.Folder; $cp = $peers.ClientPid; $sp = $peers.ServerPid
    $cj = Get-Content -Raw -LiteralPath (Join-Path $folder 'client.json') | ConvertFrom-Json
    $sj = Get-Content -Raw -LiteralPath (Join-Path $folder 'server.json') | ConvertFrom-Json
    $link = Get-Content -Raw -LiteralPath (Join-Path $folder 'endpoint.txt')
    $expected = 'cold,warmup,warm-control,warm-injection,control,injection,raw-1,raw-2,raw-3,latency-1,latency-2'
    if ($cj.Meta.Pid -ne $cp -or $sj.Meta.Pid -ne $sp -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        $cj.Meta.Mask -ne $placement.ClientMask -or $sj.Meta.Mask -ne $placement.ServerMask -or
        $cj.Meta.Processors -ne 2 -or $sj.Meta.Processors -ne 2 -or
        $cj.Windows[1].Success -ne $spec.Warm -or $sj.Windows[1].Service.Calls -ne $cj.Windows[1].Success -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        ($cj.Windows.Kind -join ',') -ne $expected -or ($sj.Windows.Kind -join ',') -ne $expected -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            ($null -ne $_.BatchMaxLatencyMs) -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $cw = @($cj.Windows | Where-Object Kind -Like 'raw-*')
    $sw = @($sj.Windows | Where-Object Kind -Like 'raw-*')
    $tail = $cj.MergedTail
    if ($tail.Count -ne 2*$tailN -or $tail.P99.High -le 0 -or $tail.P999.High -ge [long]::MaxValue) {
        throw "$name missing usable pooled tail histogram"
    }
    $tailReceipts = for($i=9; $i -lt 11; $i++){
        $left=$cj.Windows[$i]; $right=$sj.Windows[$i]
        if($left.Success -ne $tailN -or $right.Service.Calls -ne $tailN -or $left.Latency.Count -ne $tailN -or
            !$left.Raw.Final.SharedMemoryReadWait -or !$right.Raw.Final.SharedMemoryReadWait -or $left.LogicalTicks -le 0){
            throw "$name missing equal complete/physically drained tail windows"
        }
        [ordered]@{Name=$left.Kind;Count=$tailN;Seconds=$left.LogicalTicks/[double]$cj.Meta.Frequency;
            P99Us=$left.Latency.P99.High*1e6/$cj.Meta.Frequency;P999Us=$left.Latency.P999.High*1e6/$cj.Meta.Frequency}
    }
    $n = 0L; $cb = 0L; $sb = 0L; $time = 0L; $ccpu = 0L; $scpu = 0L
    $clientPending = 0L
    $afterLogical = 0L
    $windows = for ($i = 0; $i -lt 3; $i++) {
        $a = $cw[$i]; $b = $sw[$i]
        $handled = $b.Service.Calls
        if ($a.Kind -ne $b.Kind -or $a.Success -ne $windowN -or $a.Expected -ne $b.Expected -or $handled -ne $a.Success -or
            $a.LogicalTicks -le 0 -or !$a.Raw.Final.SharedMemoryReadWait -or !$b.Raw.Final.SharedMemoryReadWait -or
            $a.ClientPending -le 0 -or $null -ne $a.Waiter) {
            throw "$name inconsistent completions, path or physical drain"
        }
        $n += $a.Success; $cb += $a.Raw.Bytes; $sb += $b.Raw.Bytes
        $ccpu += $a.Raw.CpuTicks; $scpu += $b.Raw.CpuTicks; $time += $a.LogicalTicks
        $clientPending += $a.ClientPending
        $afterLogical += $a.Raw.TailBytes + $b.Raw.TailBytes
        ($a.Raw.Bytes + $b.Raw.Bytes) / [double]$a.Success
    }
    [pscustomobject]@{
        Cell=$name; Arm=$arm; Runtime=$cj.Meta.Runtime; Processors=$cj.Meta.Processors; Mask=$cj.Meta.Mask; ServerMask=$sj.Meta.Mask
        TailWindows=@($tailReceipts); PooledTailCount=$tail.Count
        Completed=$n; Bytes=$cb+$sb; ClientBytes=$cb; ServerBytes=$sb; BPerRpc=($cb+$sb)/[double]$n; Raw=@($windows)
        Qps=$n*[double]$cj.Meta.Frequency/$time; ClientCpuTicks=$ccpu; ServerCpuTicks=$scpu; CpuUsPerRpc=($ccpu+$scpu)/(10.0*$n)
        P99Us=$tail.P99.High*1e6/$cj.Meta.Frequency; P999Us=$tail.P999.High*1e6/$cj.Meta.Frequency
        TotalClientPending=$clientPending; AfterLogicalBytes=$afterLogical
        Cold=[ordered]@{ Completed=$cj.Windows[0].Success; ClientBytes=$cj.Windows[0].Raw.Bytes; ServerBytes=$sj.Windows[0].Raw.Bytes }
    }
}

function Test-SameSetup($a,$b) {
    $a.Runtime -eq $b.Runtime -and $a.Processors -eq $b.Processors -and $a.Mask -eq $b.Mask -and $a.ServerMask -eq $b.ServerMask -and $a.Completed -eq $b.Completed
}

function Compare-Pair($a,$b,$wa,$wb,[string]$order) {
    if (!(Test-SameSetup $a $b)) { throw "$order compared mismatched effective inputs" }
    $exposure = @(Compare-Census $wa $wb)
    $qps=$b.Qps/$a.Qps
    $cpu=$b.CpuUsPerRpc/$a.CpuUsPerRpc
    $p99=$b.P99Us/$a.P99Us
    $p999=$b.P999Us/$a.P999Us
    [pscustomobject]@{
        Order=$order; Stock=$a.Cell; Candidate=$b.Cell; SavedBPerRpc=$a.BPerRpc-$b.BPerRpc
        QpsRatio=$qps; CpuRatio=$cpu; P99Ratio=$p99; P999Ratio=$p999; Exposure=@($exposure)
        Comparable=(@($exposure | Where-Object { !$_.Comparable }).Count -eq 0)
        PerformanceWithinBudget=($qps -ge $limits.MinQpsRatio -and $cpu -le $limits.MaxCpuRatio)
        TailWithinBudget=($p99 -le $limits.MaxTailRatio -and $p999 -le $limits.MaxTailRatio)
    }
}

try {
    $tree = (git -C $repo rev-parse "$base^{tree}")
    if ($LASTEXITCODE -ne 0 -or $tree -cne '482438c4a3bfbc3d90e13def142b86cccea88fb3') { throw 'Wrong pinned base tree.' }
    $placement=$null
    if(!$PrepareOnly){
        . (Join-Path $PSScriptRoot 'GuestPlacement.ps1')
        . (Join-Path $PSScriptRoot 'Read-LaunchedPeerAffinity.ps1')
        $placement=Get-GuestPlacement
    }
    . (Join-Path $PSScriptRoot 'ShortSerialCensus.ps1')
    $candidateTree = git -C $repo rev-parse "$candidate^{tree}"
    if ($LASTEXITCODE -ne 0 -or $candidateTree -cne '48c1254e257b4df926538d4e276dd3e4e8f7cb38') {
        throw 'Wrong pinned candidate tree.'
    }
    Save-Json 'host.json' ([ordered]@{
        Affinity=$placement; TailMethod='Two equal drained tail histograms, count-wise merge'
        ExposureRules=$shortRules
        Load='Timed plain OneWay over Windows SHM, serial c1, default no batching'
        Scope=if ($hosted) {'GitHub-hosted Windows'} else {'Local build-only'}
        ProductHead='0f6a324731ee388060494ba55512ae073dd75e21'
        Lane=$Lane; Base=$base; BaseTree=$tree; Candidate=$candidate; CandidateTree=$candidateTree
        FixtureHead=(git -C $repo rev-parse HEAD); Spec=$spec; RunId=$env:GITHUB_RUN_ID
        RunAttempt=$env:GITHUB_RUN_ATTEMPT; ImageOS=$env:ImageOS; ImageVersion=$env:ImageVersion
        Limits=$limits; AllocationRule='Saving > max(8 B/RPC, 2 x A/A warmed-window spread)'
        RuntimeList=@(dotnet --list-runtimes); Sdk=(dotnet --version)
        CpuTiming='Sum of both process CPU deltas per raw window'
        PhysicalWaitWitness='Separate same-runner count-only companions; no witness hooks in score arms'
    })
    git -C $repo diff --quiet $candidate HEAD -- src test/SharpLink.UnitTests
    if ($LASTEXITCODE -ne 0) { throw 'Fixture checkout changed candidate product or tests.' }
    git -C $repo archive --format=tar -o $archiveA $base
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the exact stock.' }
    git -C $repo archive --format=tar -o $archiveB $candidate
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the exact candidate.' }
    $a0=Build-Arm 'A'
    $b0=Build-Arm 'B'
    $aw=Build-Arm 'A' $true
    $bw=Build-Arm 'B' $true
    if ($PrepareOnly) { $decision='PREPARE_OK'; return }
    $wa1=Invoke-ShortCell $aw $spec.Profile 1 'A' 'witness-01-ab-A'
    $wb1=Invoke-ShortCell $bw $spec.Profile 1 'B' 'witness-02-ab-B'
    $wb2=Invoke-ShortCell $bw $spec.Profile 1 'B' 'witness-03-ba-B'
    $wa2=Invoke-ShortCell $aw $spec.Profile 1 'A' 'witness-04-ba-A'
    $exposureAB=@(Compare-Census $wa1 $wb1)
    $exposureBA=@(Compare-Census $wa2 $wb2)
    Save-Json 'paired-exposure.json' ([ordered]@{AB=$exposureAB; BA=$exposureBA})
    if (@(($exposureAB+$exposureBA) | Where-Object { !$_.Comparable }).Count) {
        $decision='HOSTED_PATH_EXPOSURE_MISMATCH'
        return
    }

    # The bookend As measure drift in the same job; their variation never censors either pair.
    $a1=Invoke-Cell $a0 '01-ab-A' 'A'; $cells.Add($a1)
    $b1=Invoke-Cell $b0 '02-ab-B' 'B'; $cells.Add($b1)
    $b2=Invoke-Cell $b0 '03-ba-B' 'B'; $cells.Add($b2)
    $a2=Invoke-Cell $a0 '04-ba-A' 'A'; $cells.Add($a2)
    if (!(Test-SameSetup $a1 $a2) -or !(Test-SameSetup $b1 $b2)) { throw 'Baseline or candidate drifted to different effective inputs.' }
    $range=($a1.Raw + $a2.Raw) | Measure-Object -Minimum -Maximum
    $aa=[ordered]@{ StockArmBPerRpc=@($a1.BPerRpc,$a2.BPerRpc); StockWindowBPerRpcRange=$range.Maximum-$range.Minimum
        StockQpsA2OverA1=$a2.Qps/$a1.Qps; StockCpuA2OverA1=$a2.CpuUsPerRpc/$a1.CpuUsPerRpc
        StockP99A2OverA1=$a2.P99Us/$a1.P99Us; StockP999A2OverA1=$a2.P999Us/$a1.P999Us }
    $paired=@((Compare-Pair $a1 $b1 $wa1 $wb1 'AB'),(Compare-Pair $a2 $b2 $wa2 $wb2 'BA'))
    $envelope=[ordered]@{
        Qps=[Math]::Min($b1.Qps,$b2.Qps)/[Math]::Max($a1.Qps,$a2.Qps)
        Cpu=[Math]::Max($b1.CpuUsPerRpc,$b2.CpuUsPerRpc)/[Math]::Min($a1.CpuUsPerRpc,$a2.CpuUsPerRpc)
        P99=[Math]::Max($b1.P99Us,$b2.P99Us)/[Math]::Min($a1.P99Us,$a2.P99Us)
        P999=[Math]::Max($b1.P999Us,$b2.P999Us)/[Math]::Min($a1.P999Us,$a2.P999Us)
    }
    $requiredSaving = [Math]::Max($limits.MinSavingBPerRpc, 2 * $aa.StockWindowBPerRpcRange)
    $aa.RequiredSavingBPerRpc = $requiredSaving
    $aa.QpsWithinBudget = ([Math]::Min($a1.Qps,$a2.Qps)/[Math]::Max($a1.Qps,$a2.Qps) -ge $limits.MinQpsRatio)
    $aa.CpuWithinBudget = ([Math]::Max($a1.CpuUsPerRpc,$a2.CpuUsPerRpc)/[Math]::Min($a1.CpuUsPerRpc,$a2.CpuUsPerRpc) -le $limits.MaxCpuRatio)
    $aa.P99WithinBudget = ([Math]::Max($a1.P99Us,$a2.P99Us)/[Math]::Min($a1.P99Us,$a2.P99Us) -le $limits.MaxTailRatio)
    $aa.P999WithinBudget = ([Math]::Max($a1.P999Us,$a2.P999Us)/[Math]::Min($a1.P999Us,$a2.P999Us) -le $limits.MaxTailRatio)
    $aa.Stable = $aa.QpsWithinBudget -and $aa.CpuWithinBudget -and $aa.P99WithinBudget -and $aa.P999WithinBudget
    $decision='HOSTED_PAIRED_DIAGNOSTIC'
    if (@($paired | Where-Object { !$_.Comparable }).Count) { $decision='HOSTED_PATH_EXPOSURE_MISMATCH' }
    elseif (!$aa.Stable) { $decision='HOSTED_AA_UNSTABLE' }
    elseif (@($paired | Where-Object {
        $_.SavedBPerRpc -le $requiredSaving -or !$_.PerformanceWithinBudget -or !$_.TailWithinBudget
    }).Count -eq 0) { $decision='HOSTED_PINNED_QUALIFIED' }
} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Candidate=$candidate; Profile=$spec.Profile
        HostClass=if ($hosted) {'github-hosted'} else {'prepare-only'}
        Aa=$aa; Paired=$paired; WorstCandidateVsBestStock=$envelope; Cells=$cells.ToArray(); Witnesses=$witnesses.ToArray(); Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}