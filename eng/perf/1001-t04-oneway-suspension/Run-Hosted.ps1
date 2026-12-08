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
$root = Join-Path $OutputBase "transport-oneway-suspension-direct-$Lane"
if (Test-Path -LiteralPath $root) { throw "Preserve existing receipts: $root" }
$receipts = Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)

$base = 'e5998cf43a12c53816e5e608025789c2949b2f06'
$product = '225cb02f06ea9904a82847261e6365cad687d6f7'
$baseExpectedTree = '1806c8fb3378e1da4dd788ef20d61c97e8344046'
$productExpectedTree = '03224d9fcda78da05257e56d80d12fd69a36f24b'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$patch = Join-Path $root "$Lane.patch"
$archive = Join-Path $root 'stock.tar'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$spec = switch ($Lane) {
    'T02' { @{ Profile='shm-spill-c1';   Fixture='SharpLink.LocalAllocation';   N=32768;  Tail=16384; C=1; Smoke='--verify-spill' } }
    'T04' { @{ Profile='shm-oneway-timed'; Fixture='SharpLink.OneWayAllocation'; N=98304; Tail=65536; C=1; Smoke=$null } }
    'T05' { @{ Profile='shm-batch-c8';  Fixture='SharpLink.LocalAllocation';   N=65536;  Tail=65536; C=8; Smoke='--verify-batch' } }
}
$limits = [ordered]@{ MinQpsRatio=0.97; MaxCpuRatio=1.03; MaxTailRatio=1.10; MinSavingBPerRpc=8.0
    MinOneWayPendingRatio=0.95; MaxOneWayPendingDelta=0.01; MaxWaitCountDeltaPerRpc=0.05; MaxSpillDrainDeltaPerRpc=0.01; MaxSpillByteRatioDelta=0.001 }
$cells = [Collections.Generic.List[object]]::new()
$paired = @()
$aa = $null
$decision = 'INCOMPLETE'
$failure = $null

function Save-Json($name, $value) {
    ConvertTo-Json -InputObject $value -Depth 19 | Set-Content -LiteralPath (Join-Path $receipts $name) -Encoding utf8
}

function Build-Arm([string]$arm) {
    $path = Join-Path $root $arm
    [void][IO.Directory]::CreateDirectory($path)
    tar.exe -xf $archive -C $path
    if ($LASTEXITCODE -ne 0) { throw "Unable to expand stock for $arm" }
    $fixture = "test\$($spec.Fixture)"
    Copy-Item -LiteralPath (Join-Path $repo $fixture) -Destination (Join-Path $path 'test') -Recurse
    Push-Location $path
    try {
        if ($arm -eq 'B') {
            git apply --check $patch
            if ($LASTEXITCODE -ne 0) { throw 'Candidate does not apply to the pinned stock' }
            git apply $patch
            if ($LASTEXITCODE -ne 0) { throw 'Unable to apply the exact candidate patch' }
        }
        if ($Lane -eq 'T04') { & (Join-Path $PSScriptRoot 'Add-WaitWitness.ps1') -Root $path -Arm $arm }
        dotnet build (Join-Path $fixture "$($spec.Fixture).csproj") -c Release --disable-build-servers -m:4 --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "build-$arm.log") | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "Build $arm failed" }
        $exe = Join-Path $path "$fixture\bin\Release\net10.0\SharpLink.Benchmarks.exe"
        if ($spec.Smoke) {
            & $exe $spec.Smoke 2>&1 | Tee-Object -FilePath (Join-Path $receipts "verify-$arm.log") | Write-Host
            if ($LASTEXITCODE -ne 0) { throw "Actual SHM functional check failed on $arm" }
        }
        return $exe
    } finally { Pop-Location }
}

function Start-Peer([string]$exe, [string]$role, [string]$folder, [string]$prefix) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $folder
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in @($role, $spec.Profile, $folder, $prefix, '0', 'hosted-formal')) { $info.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($info)
}

function Dispose-Peer([Diagnostics.Process]$peer) {
    if ($null -eq $peer) { return }
    try {
        if (!$peer.HasExited) {
            $peer.Kill()
            $peer.WaitForExit()
        }
    } finally { $peer.Dispose() }
}

function Assert-DirectWait($window, [string]$context) {
    $w=$window.Waiter
    $n=$window.Success
    if ($n -le 0 -or $null -eq $w -or $w.Observed -ne $n -or $w.Direct -ne $n -or
        $w.Rented -ne $n -or $w.Consumed -ne $n -or $w.Settled -ne $n -or
        $w.Pending -lt $limits.MinOneWayPendingRatio*$n -or $w.Pending -gt $n -or
        $w.Registered -lt $limits.MinOneWayPendingRatio*$n -or $w.Registered -gt $w.Pending) {
        throw "$context failed the direct slot, true suspension, or physical settlement witness: $($w | ConvertTo-Json -Compress)"
    }
}

function Invoke-Cell([string]$exe, [string]$name, [string]$arm) {
    $folder = Join-Path $receipts $name
    [void][IO.Directory]::CreateDirectory($folder)
    $prefix = 'Local\SharpLinkHostedTransport-' + [guid]::NewGuid().ToString('N') + '-'
    $s = $null; $c = $null
    try {
        $s = Start-Peer $exe server $folder $prefix
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(25)
        while (!(Test-Path -LiteralPath (Join-Path $folder 'endpoint.txt'))) {
            if ($s.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline) { throw "$name server did not become ready" }
            Start-Sleep -Milliseconds 35
        }
        $c = Start-Peer $exe client $folder $prefix
        if (!$c.WaitForExit(220000) -or $c.ExitCode -ne 0) { throw "$name client failed" }
        if (!$s.WaitForExit(15000) -or $s.ExitCode -ne 0) { throw "$name server did not drain and exit" }
        $cp = $c.Id; $sp = $s.Id
    } finally {
        try { Dispose-Peer $c } finally { Dispose-Peer $s }
    }

    $cj = Get-Content -Raw -LiteralPath (Join-Path $folder 'client.json') | ConvertFrom-Json
    $sj = Get-Content -Raw -LiteralPath (Join-Path $folder 'server.json') | ConvertFrom-Json
    $link = Get-Content -Raw -LiteralPath (Join-Path $folder 'endpoint.txt')
    $expected = 'cold,warmup,warm-control,warm-injection,control,injection,raw-1,raw-2,raw-3,latency'
    if ($cj.Meta.Pid -ne $cp -or $sj.Meta.Pid -ne $sp -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        $cj.Meta.Mask -ne $sj.Meta.Mask -or $cj.Meta.Processors -ne $sj.Meta.Processors -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        ($cj.Windows.Kind -join ',') -ne $expected -or ($sj.Windows.Kind -join ',') -ne $expected -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            ($Lane -eq 'T05' -and $_.BatchMaxLatencyMs -ne 1) -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $cw = @($cj.Windows | Where-Object Kind -Like 'raw-*')
    $sw = @($sj.Windows | Where-Object Kind -Like 'raw-*')
    $tail = $cj.Windows[-1].Latency
    if ($Lane -eq 'T04') { Assert-DirectWait $cj.Windows[-1] "$name/latency" }
    if ($tail.Count -ne $spec.Tail -or $tail.P99.High -le 0 -or $tail.P999.High -ge [long]::MaxValue) {
        throw "$name missing usable tail window"
    }
    $n = 0L; $cb = 0L; $sb = 0L; $time = 0L; $ccpu = 0L; $scpu = 0L
    $clientPending = 0L; $ctimers = 0L; $stimers = 0L
    $physicalWait = @{Observed=0L;Pending=0L;Rented=0L;Settled=0L;Direct=0L;Consumed=0L;Registered=0L}
    $afterLogical = 0L
    $cs = @{Drains=0L;Bytes=0L;PendingWaits=0L;ArmAttempts=0L}
    $ss = @{Drains=0L;Bytes=0L;PendingWaits=0L}
    $windows = for ($i = 0; $i -lt 3; $i++) {
        $a = $cw[$i]; $b = $sw[$i]
        $handled = if ($Lane -eq 'T05') { $b.Handler.Calls } else { $b.Service.Calls }
        if ($a.Kind -ne $b.Kind -or $a.Success -ne $spec.N -or $a.Expected -ne $b.Expected -or $handled -ne $a.Success -or
            $a.LogicalTicks -le 0 -or !$a.Raw.Final.SharedMemoryReadWait -or !$b.Raw.Final.SharedMemoryReadWait -or
            ($Lane -eq 'T04' -and $a.ClientPending -le 0) -or
            ($Lane -eq 'T05' -and ($a.BatchTimers -le 0 -or $b.BatchTimers -le 0))) {
            throw "$name inconsistent completions, path or physical drain"
        }
        if ($Lane -eq 'T02') {
            if ($null -eq $b.Spill -or $a.Spill.PendingWaits -le 0 -or $a.Spill.Drains -lt $a.Success -or
                $a.Spill.Bytes -lt $a.Success * 98304L -or $a.Spill.PendingWaits -gt $a.WriterWaitArms) {
                throw "$name did not confirm actual suspended space waits and nonempty 96 KiB spill drains"
            }
            foreach ($metric in 'Drains','Bytes','PendingWaits') {
                $cs[$metric] += $a.Spill.$metric
                $ss[$metric] += $b.Spill.$metric
            }
            $cs.ArmAttempts += $a.WriterWaitArms
        }
        $n += $a.Success; $cb += $a.Raw.Bytes; $sb += $b.Raw.Bytes
        $ccpu += $a.Raw.CpuTicks; $scpu += $b.Raw.CpuTicks; $time += $a.LogicalTicks
        $clientPending += $a.ClientPending
        if ($Lane -eq 'T04') {
            Assert-DirectWait $a "$name/$($a.Kind)"
            foreach($metric in 'Observed','Pending','Rented','Settled','Direct','Consumed','Registered'){ $physicalWait[$metric] += $a.Waiter.$metric }
        }
        $ctimers += $a.BatchTimers; $stimers += $b.BatchTimers
        $afterLogical += $a.Raw.TailBytes + $b.Raw.TailBytes
        ($a.Raw.Bytes + $b.Raw.Bytes) / [double]$a.Success
    }
    [pscustomobject]@{
        Cell=$name; Arm=$arm; Runtime=$cj.Meta.Runtime; Processors=$cj.Meta.Processors; Mask=$cj.Meta.Mask
        Completed=$n; Bytes=$cb+$sb; ClientBytes=$cb; ServerBytes=$sb; BPerRpc=($cb+$sb)/[double]$n; Raw=@($windows)
        Qps=$n*[double]$cj.Meta.Frequency/$time; ClientCpuTicks=$ccpu; ServerCpuTicks=$scpu; CpuUsPerRpc=($ccpu+$scpu)/(10.0*$n)
        P99Us=$tail.P99.High*1e6/$cj.Meta.Frequency; P999Us=$tail.P999.High*1e6/$cj.Meta.Frequency
        TotalClientPending=$clientPending; PhysicalWait=$physicalWait; TailPhysicalWait=$cj.Windows[-1].Waiter; BatchTimers=@($ctimers,$stimers); Spill=@($cs,$ss); AfterLogicalBytes=$afterLogical
        Cold=[ordered]@{ Completed=$cj.Windows[0].Success; ClientBytes=$cj.Windows[0].Raw.Bytes; ServerBytes=$sj.Windows[0].Raw.Bytes }
    }
}

function Test-SameSetup($a,$b) {
    $a.Runtime -eq $b.Runtime -and $a.Processors -eq $b.Processors -and $a.Mask -eq $b.Mask -and $a.Completed -eq $b.Completed
}

function Compare-Pair($a,$b,[string]$order) {
    if (!(Test-SameSetup $a $b)) { throw "$order compared mismatched effective inputs" }
    $exposure = if ($Lane -eq 'T02') {
        @(
            for ($i=0; $i -lt 2; $i++) {
                $x=$a.Spill[$i]; $y=$b.Spill[$i]
                $waitDelta=[Math]::Abs($x.PendingWaits/$a.Completed-$y.PendingWaits/$b.Completed)
                $drainDelta=[Math]::Abs($x.Drains/$a.Completed-$y.Drains/$b.Completed)
                $spillByteDelta=[Math]::Abs($x.Bytes/$a.Completed-$y.Bytes/$b.Completed)
                $baseBytes=$x.Bytes/$a.Completed
                [pscustomobject]@{
                    Peer=@('request-writer','reply-writer')[$i]
                    A=[ordered]@{WaitsPerRpc=$x.PendingWaits/$a.Completed;DrainsPerRpc=$x.Drains/$a.Completed;SpillBytesPerRpc=$baseBytes}
                    B=[ordered]@{WaitsPerRpc=$y.PendingWaits/$b.Completed;DrainsPerRpc=$y.Drains/$b.Completed;SpillBytesPerRpc=$y.Bytes/$b.Completed}
                    Comparable=($waitDelta -le $limits.MaxWaitCountDeltaPerRpc -and $drainDelta -le $limits.MaxSpillDrainDeltaPerRpc -and
                        $spillByteDelta -le [Math]::Max(1, $limits.MaxSpillByteRatioDelta*$baseBytes))
                }
            }
        )
    } elseif ($Lane -eq 'T04') {
        $ap = $a.PhysicalWait.Pending / [double]$a.Completed
        $bp = $b.PhysicalWait.Pending / [double]$b.Completed
        $ar = $a.PhysicalWait.Registered / [double]$a.Completed
        $br = $b.PhysicalWait.Registered / [double]$b.Completed
        $tp = [Math]::Abs($a.TailPhysicalWait.Pending-$b.TailPhysicalWait.Pending) / [double]$spec.Tail
        $tr = [Math]::Abs($a.TailPhysicalWait.Registered-$b.TailPhysicalWait.Registered) / [double]$spec.Tail
        @([pscustomobject]@{
            Peer='client direct OneWay deadline slot'
            A=$a.PhysicalWait; B=$b.PhysicalWait
            PendingRatios=@($ap,$bp); RegistrationRatios=@($ar,$br)
            TailPendingDelta=$tp; TailRegistrationDelta=$tr
            Comparable=($ap -ge $limits.MinOneWayPendingRatio -and $bp -ge $limits.MinOneWayPendingRatio -and
                $ar -ge $limits.MinOneWayPendingRatio -and $br -ge $limits.MinOneWayPendingRatio -and
                [Math]::Abs($ap-$bp) -le $limits.MaxOneWayPendingDelta -and
                [Math]::Abs($ar-$br) -le $limits.MaxOneWayPendingDelta -and
                $tp -le $limits.MaxOneWayPendingDelta -and $tr -le $limits.MaxOneWayPendingDelta)
        })
    } else { @() }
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
    if ($LASTEXITCODE -ne 0 -or $tree -ne $baseExpectedTree) { throw 'Cannot resolve exact pinned base tree.' }
    $candidateTree = (git -C $repo rev-parse "$product^{tree}")
    if ($LASTEXITCODE -ne 0 -or $candidateTree -ne $productExpectedTree) { throw 'Cannot resolve exact candidate tree.' }
    Save-Json 'host.json' ([ordered]@{
        Scope=if ($hosted) {'GitHub-hosted Windows'} else {'Build and functional preflight only'}
        Lane=$Lane; Base=$base; Tree=$tree; Product=$product; ProductTree=$candidateTree; SourceHead=(git -C $repo rev-parse HEAD); Spec=$spec; RunId=$env:GITHUB_RUN_ID
        RunAttempt=$env:GITHUB_RUN_ATTEMPT; ImageOS=$env:ImageOS; ImageVersion=$env:ImageVersion; RunnerName=$env:RUNNER_NAME
        Limits=$limits; AllocationRule='Saving > max(8 B/RPC, 2 x A/A warmed-window spread)'; RuntimeList=@(dotnet --list-runtimes); Sdk=(dotnet --version); CpuTiming='Sum of two Process.TotalProcessorTime deltas per raw window'
        PhysicalWaitWitness='Identical audit in both arms: direct slot exact rents, true registered suspension, physical settlement, and caller GetResult. No emission Task path accepted.'
        SpillWitness=if ($Lane -eq 'T02') {'Same tracing seams in A/B, actual nonempty spill-drain bytes and space pulse OnCompleted registrations. Not attempted arms.'}
    })
    git -C $repo diff --quiet $product HEAD -- src test/SharpLink.UnitTests
    if ($LASTEXITCODE -ne 0) { throw 'Validation checkout must not alter either pinned product or test source.' }
    $sourceNames = @(git -C $repo diff --name-only $base $product -- src)
    if (($sourceNames -join ',') -ne 'src/SharpLink.Client/SharpLinkClient.Invokers.cs,src/SharpLink.Client/SharpLinkClient.LogicalInvocation.cs') {
        throw 'Expected only the original plain OneWay direct logical-ownership scope.'
    }
    git -C $repo diff --binary "--output=$patch" $base $product -- src
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the exact candidate source patch.' }
    git -C $repo archive --format=tar -o $archive $base
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the pinned base.' }
    $a0=Build-Arm 'A'
    $b0=Build-Arm 'B'
    if ($PrepareOnly) { $decision='PREPARE_OK'; return }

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
    $paired=@((Compare-Pair $a1 $b1 'AB'),(Compare-Pair $a2 $b2 'BA'))
    $requiredSaving = [Math]::Max($limits.MinSavingBPerRpc, 2 * $aa.StockWindowBPerRpcRange)
    $aa.RequiredSavingBPerRpc = $requiredSaving
    $decision='HOSTED_PAIRED_DIAGNOSTIC'
    if (@($paired | Where-Object { !$_.Comparable }).Count) { $decision='HOSTED_PATH_EXPOSURE_MISMATCH' }
    elseif (@($paired | Where-Object {
        $_.SavedBPerRpc -le $requiredSaving -or !$_.PerformanceWithinBudget -or !$_.TailWithinBudget
    }).Count -eq 0) { $decision='HOSTED_SHORT_DIRECTIONAL_DIAGNOSTIC_NOT_QUALIFIED' }
} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Profile=$spec.Profile; HostClass=if ($hosted) {'github-hosted'} else {'prepare-only'}
        Aa=$aa; Paired=$paired; Cells=$cells.ToArray(); Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}
