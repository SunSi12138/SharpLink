[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [switch]$PrepareOnly,
    [string]$OutputBase
)
$ErrorActionPreference = 'Stop'
$Lane = 'T02'
$hosted = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted' -and $env:RUNNER_OS -eq 'Windows'
if (!$hosted -and !$PrepareOnly) { throw 'Timed peer roles may only run on a GitHub-hosted Windows runner.' }
if (!$OutputBase) { $OutputBase = $env:RUNNER_TEMP }
if (!$OutputBase) { throw 'Set a separate output root for any local build-only check.' }
$root = Join-Path $OutputBase "transport-staging-brackets-$Lane"
if (Test-Path -LiteralPath $root) { throw "Preserve existing receipts: $root" }
$receipts = Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)

# Quote both inputs by commit and tree. The locally synthesized commit need not be pushed.
$base = '6b4a77e452b3c235142b6f145a0dd25bb3d26cc7'
$product = '6cd06052c29081131e09d8433c5574d5dee986dc'
$expectedBaseTree = '482438c4a3bfbc3d90e13def142b86cccea88fb3'
$expectedCandidateTree = '7ef540e96c1c910829dbf0b44fad820daf372ffd'
$repo = (Resolve-Path -LiteralPath $Repo).Path
$fixtureRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$archives = @{ A = (Join-Path $root 'A.tar'); B = (Join-Path $root 'B.tar') }
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$spec = @{ Profile='shm-spill-c1'; Fixture='SharpLink.LocalAllocation'; N=98304; C=1; Warm=8192
    TailBlocks=12; DiagnosticTailBlocks=4; BlockSize=32768; TailTotal=393216; TailScored=262144; Smoke='--verify-spill' }
$limits = [ordered]@{ MinQpsRatio=0.97; MaxCpuRatio=1.03; MaxTailRatio=1.10; MinSavingBPerRpc=8.0
    MaxWaitCountDeltaPerRpc=0.005; MaxSpillDrainDeltaPerRpc=0.01; MaxSpillByteRatioDelta=0.001; MaxStageEpochDelta=0.01; MaxStagePrefixRatioDelta=0.01 }
$cells = [Collections.Generic.List[object]]::new()
$paired = @()
$aa = $null
$aaAll = $null
$decision = 'INCOMPLETE'
$failure = $null

function Save-Json($name, $value) {
    ConvertTo-Json -InputObject $value -Depth 19 | Set-Content -LiteralPath (Join-Path $receipts $name) -Encoding utf8
}

function Build-Arm([string]$arm) {
    $path = Join-Path $root $arm
    [void][IO.Directory]::CreateDirectory($path)
    tar.exe -xf $archives[$arm] -C $path
    if ($LASTEXITCODE -ne 0) { throw "Unable to expand the pinned archive for $arm" }
    $fixture = "test\$($spec.Fixture)"
    Copy-Item -LiteralPath (Join-Path $fixtureRoot $fixture) -Destination (Join-Path $path 'test') -Recurse
    Push-Location $path
    try {
        & (Join-Path $PSScriptRoot 'Add-SpillWitness.ps1') -Root $path
        $revision = if ($arm -eq 'A') { $base } else { $product }
        dotnet build (Join-Path $fixture "$($spec.Fixture).csproj") -c Release --disable-build-servers -m:4 "-p:SourceRevisionId=$revision" --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "build-$arm.log") | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "Build $arm failed" }
        $exe = Join-Path $path "$fixture\bin\Release\net10.0\SharpLink.Benchmarks.exe"
        $directory = Split-Path -Parent $exe
        $versions = [ordered]@{}
        foreach ($part in 'Runtime','Client','Server','Benchmarks') {
            $name = "SharpLink.$part.dll"
            $version = (Get-Item -LiteralPath (Join-Path $directory $name)).VersionInfo.ProductVersion
            if (!$version.EndsWith("+$revision",[StringComparison]::Ordinal)) { throw "Wrong $arm $part revision: $version" }
            $versions[$name] = $version
        }
        Save-Json "binary-$arm.json" ([ordered]@{Revision=$revision; Path=$exe; Versions=$versions})
        if ($spec.Smoke) {
            & $exe $spec.Smoke 2>&1 | Tee-Object -FilePath (Join-Path $receipts "verify-$arm.log") | Write-Host
            if ($LASTEXITCODE -ne 0) { throw "Actual SHM functional check failed on $arm" }
        }
        & $exe --verify-tail-blocks (Join-Path $receipts "tail-control-$arm.bin") 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "tail-control-$arm.log") | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "12/8 raw-bin control failed for $arm" }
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
        if (!$c.WaitForExit(320000) -or $c.ExitCode -ne 0) { throw "$name client failed" }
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
        $cj.Meta.Mask -ne $sj.Meta.Mask -or $cj.Meta.Mask -ne $guestMask -or
        $cj.Meta.Processors -ne $sj.Meta.Processors -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        ($cj.Windows.Kind -join ',') -ne $expected -or ($sj.Windows.Kind -join ',') -ne $expected -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            $null -ne $_.BatchMaxLatencyMs -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $cw = @($cj.Windows | Where-Object Kind -Like 'raw-*')
    $sw = @($sj.Windows | Where-Object Kind -Like 'raw-*')
    $latencyClient = $cj.Windows[-1]; $latencyServer = $sj.Windows[-1]; $tail = $latencyClient.Latency
    if ($tail.Count -ne $spec.TailScored -or $tail.P99.High -le 0 -or $tail.P999.High -ge [long]::MaxValue -or
        $cj.Windows[1].Expected -ne $spec.Warm -or $sj.Windows[1].Expected -ne $spec.Warm -or
        @($latencyClient.Blocks).Count -ne $spec.TailBlocks -or
        (Get-Item -LiteralPath (Join-Path $folder 'latency.blocks.bin')).Length -ne ($spec.TailBlocks * 56 * 256 * 4)) {
        throw "$name missing exact warmup and usable twelve/eight-block tail"
    }
    $tailBlocks = @(
        for ($i=0; $i -lt $spec.TailBlocks; $i++) {
            $b = $latencyClient.Blocks[$i]
            if ($b.Block -ne ($i+1) -or $b.Scored -ne ($i -ge $spec.DiagnosticTailBlocks) -or
                $b.Tail.Count -ne $spec.BlockSize -or $b.Tail.P99.High -le 0 -or $b.Tail.P999.High -ge [long]::MaxValue) {
                throw "$name invalid retained tail block $($i+1)"
            }
            [pscustomobject]@{Block=$b.Block;Scored=$b.Scored;Count=$b.Tail.Count
                P99Us=$b.Tail.P99.High*1e6/$cj.Meta.Frequency;P999Us=$b.Tail.P999.High*1e6/$cj.Meta.Frequency}
        }
    )
    $tailN=$spec.TailTotal
    if ($latencyClient.Success -ne $tailN -or $latencyClient.Expected -ne $tailN -or
        $latencyServer.Expected -ne $tailN -or $latencyServer.Service.Calls -ne $tailN -or
        !$latencyClient.Raw.Final.SharedMemoryReadWait -or !$latencyServer.Raw.Final.SharedMemoryReadWait -or
        $latencyClient.Spill.Drains -ne $tailN -or $latencyClient.Spill.Bytes -ne 98347L * $tailN -or
        $latencyClient.Spill.PendingWaits -lt 0.995 * $tailN -or $latencyClient.Spill.PendingWaits -gt $latencyClient.WriterWaitArms -or
        $latencyServer.Staging.Epochs -ne $tailN -or $latencyServer.Staging.PrefixBytes -le 0) {
        throw "$name missing true tail spill, staging, pending or physical drain"
    }
    $n = 0L; $cb = 0L; $sb = 0L; $time = 0L; $ccpu = 0L; $scpu = 0L
    $clientPending = 0L; $ctimers = 0L; $stimers = 0L
    $afterLogical = 0L
    $cs = @{Drains=0L;Bytes=0L;PendingWaits=0L;ArmAttempts=0L}
    $ss = @{Drains=0L;Bytes=0L;PendingWaits=0L}
    $cr = @{Epochs=0L;PrefixBytes=0L}
    $sr = @{Epochs=0L;PrefixBytes=0L}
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
            if ($null -eq $a.Staging -or $null -eq $b.Staging -or
                $b.Staging.Epochs -lt 0.95 * $a.Success -or $b.Staging.PrefixBytes -le 0) {
                throw "$name missing genuinely staged request prefixes"
            }
            foreach ($metric in 'Epochs','PrefixBytes') {
                $cr[$metric] += $a.Staging.$metric
                $sr[$metric] += $b.Staging.$metric
            }
        }
        $n += $a.Success; $cb += $a.Raw.Bytes; $sb += $b.Raw.Bytes
        $ccpu += $a.Raw.CpuTicks; $scpu += $b.Raw.CpuTicks; $time += $a.LogicalTicks
        $clientPending += $a.ClientPending
        $ctimers += $a.BatchTimers; $stimers += $b.BatchTimers
        $afterLogical += $a.Raw.TailBytes + $b.Raw.TailBytes
        ($a.Raw.Bytes + $b.Raw.Bytes) / [double]$a.Success
    }
    [pscustomobject]@{
        Cell=$name; Arm=$arm; Runtime=$cj.Meta.Runtime; Processors=$cj.Meta.Processors; Mask=$cj.Meta.Mask
        Completed=$n; Frequency=$cj.Meta.Frequency; Bytes=$cb+$sb; ClientBytes=$cb; ServerBytes=$sb
        BPerRpc=($cb+$sb)/[double]$n; Raw=@($windows); BinaryRevision=if($arm -eq 'A'){$base}else{$product}
        ClientPid=$cp; ServerPid=$sp; PhysicalSession=$cj.Meta.PhysicalSession
        Tail=[ordered]@{Completed=$tailN; Blocks=$tailBlocks; ScoredRpcCount=$tail.Count; Spill=@($latencyClient.Spill,$latencyServer.Spill)
            Staging=@($latencyClient.Staging,$latencyServer.Staging)}
        Qps=$n*[double]$cj.Meta.Frequency/$time; ClientCpuTicks=$ccpu; ServerCpuTicks=$scpu; CpuUsPerRpc=($ccpu+$scpu)/(10.0*$n)
        P99Us=$tail.P99.High*1e6/$cj.Meta.Frequency; P999Us=$tail.P999.High*1e6/$cj.Meta.Frequency
        TotalClientPending=$clientPending; BatchTimers=@($ctimers,$stimers); Spill=@($cs,$ss); Staging=@($cr,$sr); AfterLogicalBytes=$afterLogical
        Cold=[ordered]@{ Completed=$cj.Windows[0].Success; ClientBytes=$cj.Windows[0].Raw.Bytes; ServerBytes=$sj.Windows[0].Raw.Bytes }
    }
}

function Test-SameSetup($a,$b) {
    $a.Runtime -eq $b.Runtime -and $a.Processors -eq $b.Processors -and $a.Mask -eq $b.Mask -and $a.Completed -eq $b.Completed -and $a.Frequency -eq $b.Frequency -and $a.Tail.ScoredRpcCount -eq $b.Tail.ScoredRpcCount
}

function Compare-Exposure($a,$b,[string]$phase) {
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
                    Phase=$phase; Comparable=($waitDelta -le $limits.MaxWaitCountDeltaPerRpc -and $drainDelta -le $limits.MaxSpillDrainDeltaPerRpc -and
                        $spillByteDelta -le [Math]::Max(1, $limits.MaxSpillByteRatioDelta*$baseBytes))
                }
            }
        )
        @(
            for ($i=0; $i -lt 2; $i++) {
                $x=$a.Staging[$i]; $y=$b.Staging[$i]
                $ar=$x.Epochs/[double]$a.Completed; $br=$y.Epochs/[double]$b.Completed
                $ab=$x.PrefixBytes/[double]$a.Completed; $bb=$y.PrefixBytes/[double]$b.Completed
                [pscustomobject]@{
                    Peer=@('reply-reader','request-reader')[$i]
                    A=[ordered]@{EpochsPerRpc=$ar;InitialPrefixBytesPerRpc=$ab}
                    B=[ordered]@{EpochsPerRpc=$br;InitialPrefixBytesPerRpc=$bb}
                    Phase=$phase; Comparable=([Math]::Abs($ar-$br) -le $limits.MaxStageEpochDelta -and
                        [Math]::Abs($ab-$bb) -le [Math]::Max(1,$limits.MaxStagePrefixRatioDelta*$ab))
                }
            }
        )
}

function Compare-Pair($a,$b,[string]$order) {
    if (!(Test-SameSetup $a $b)) { throw "$order compared mismatched effective inputs" }
    $exposure=@(
        Compare-Exposure $a $b 'raw'
        Compare-Exposure $a.Tail $b.Tail 'tail'
    )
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

function Get-StockGate($stockCells) {
    $duration=@($stockCells | ForEach-Object Qps) | Measure-Object -Minimum -Maximum
    $cpu=@($stockCells | ForEach-Object CpuUsPerRpc) | Measure-Object -Minimum -Maximum
    $p99=@($stockCells | ForEach-Object P99Us) | Measure-Object -Minimum -Maximum
    $p999=@($stockCells | ForEach-Object P999Us) | Measure-Object -Minimum -Maximum
    $alloc=@($stockCells | ForEach-Object { $_.Raw }) | Measure-Object -Minimum -Maximum
    $minQps=$duration.Minimum/$duration.Maximum; $maxCpu=$cpu.Maximum/$cpu.Minimum
    $maxP99=$p99.Maximum/$p99.Minimum; $maxP999=$p999.Maximum/$p999.Minimum
    $stockTests=@(
        for($i=0;$i -lt $stockCells.Count;$i++) {
            for($j=$i+1;$j -lt $stockCells.Count;$j++) {
                Compare-Pair $stockCells[$i] $stockCells[$j] 'stock'
            }
        }
    )
    $same=@($stockTests | Where-Object { !$_.Comparable }).Count -eq 0
    [ordered]@{Cells=@($stockCells.Cell);QpsMinMaxRatio=$minQps;CpuMaxMinRatio=$maxCpu
        P99MaxMinRatio=$maxP99;P999MaxMinRatio=$maxP999;StockWindowBPerRpcRange=($alloc.Maximum-$alloc.Minimum)
        RequiredSavingBPerRpc=[Math]::Max($limits.MinSavingBPerRpc,2.0*($alloc.Maximum-$alloc.Minimum))
        StockSetupAndExposureMatched=$same
        Within=($same -and $minQps -ge $limits.MinQpsRatio -and $maxCpu -le $limits.MaxCpuRatio -and
            $maxP99 -le $limits.MaxTailRatio -and $maxP999 -le $limits.MaxTailRatio)}
}

try {
    $tree = (git -C $repo rev-parse "$base^{tree}")
    if ($LASTEXITCODE -ne 0 -or $tree -ne $expectedBaseTree) { throw 'Pinned base tree is missing or wrong.' }
    $candidateTree = (git -C $repo merge-tree --write-tree $base $product)
    if ($LASTEXITCODE -ne 0 -or $candidateTree -ne $expectedCandidateTree) { throw 'Pinned dev/PR composition is missing, conflicting or wrong.' }
    $controller = Get-Process -Id $PID
    try { $guestMask = $controller.ProcessorAffinity.ToInt64() } finally { $controller.Dispose() }
    if ($guestMask -le 0) { throw 'No guest affinity readback.' }
    $guest = @()
    if (!$PrepareOnly) {
        $guest = @(Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors)
    }
    Save-Json 'host.json' ([ordered]@{
        Scope=if ($PrepareOnly) {'Build and functional preflight only'} else {'GitHub-hosted Windows'}
        Lane=$Lane; Base=$base; BaseTree=$tree; ProductHead=$product; CandidateTree=$candidateTree; Spec=$spec; RunId=$env:GITHUB_RUN_ID
        RunAttempt=$env:GITHUB_RUN_ATTEMPT; ImageOS=$env:ImageOS; ImageVersion=$env:ImageVersion; RunnerName=$env:RUNNER_NAME
        GuestProcessorInventory=$guest; GuestControllerAffinity=$guestMask
        Watchdog='Fixture only: usual worker 65s, long tail worker 150s, server long-tail logical handoff 160s and cell client 320s.'
        Placement='Both roles inherit the same guest affinity and verify it for each cell. The hosted VM cannot verify or reserve host CCD placement; this is not native 7950X 4+4 evidence.'
        Plan='Exact A1-A2 first; stop before B if stock gates fail. B1-B2-A3 only after a pass. Compare nearest opposite-order pairs, verify all three stock cells. Keep all 12 tail blocks, score merged 5-12.'
        Limits=$limits; AllocationRule='Saving > max(8 B/RPC, 2 x all-stock warmed-window spread)'; RuntimeList=@(dotnet --list-runtimes); Sdk=(dotnet --version); CpuTiming='Sum of two Process.TotalProcessorTime deltas per raw window'
        SpillWitness=if ($Lane -eq 'T02') {'Same tracing seams in A/B, actual spill drains, pending space continuations, and reader staging epochs/prefix bytes.'}
    })
    git -C $repo archive --format=tar -o $archives['A'] $base
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the pinned base.' }
    git -C $repo archive --format=tar -o $archives['B'] $candidateTree
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the pinned candidate tree.' }
    $a0=Build-Arm 'A'
    $b0=Build-Arm 'B'
    if ($PrepareOnly) { $decision='PREPARE_OK'; return }

    $a1=Invoke-Cell $a0 '01-A1' 'A'; $cells.Add($a1)
    $a2=Invoke-Cell $a0 '02-A2' 'A'; $cells.Add($a2)
    $aa=Get-StockGate @($a1,$a2)
    Save-Json 'stock-first.json' $aa
    if (!$aa.Within) { $decision='HOSTED_STOCK_HEAD_INCONCLUSIVE'; return }

    $b1=Invoke-Cell $b0 '03-B1' 'B'; $cells.Add($b1)
    $b2=Invoke-Cell $b0 '04-B2' 'B'; $cells.Add($b2)
    $a3=Invoke-Cell $a0 '05-A3' 'A'; $cells.Add($a3)
    $aaAll=Get-StockGate @($a1,$a2,$a3)
    $paired=@((Compare-Pair $a2 $b1 'AB'),(Compare-Pair $a3 $b2 'BA'))
    $requiredSaving = $aaAll.RequiredSavingBPerRpc
    $decision='HOSTED_PAIRED_DIAGNOSTIC'
    if (!$aaAll.Within) { $decision='HOSTED_STOCK_BOOKEND_INCONCLUSIVE' }
    elseif (@($paired | Where-Object { !$_.Comparable }).Count) { $decision='HOSTED_PATH_EXPOSURE_MISMATCH' }
    elseif (@($paired | Where-Object {
        $_.SavedBPerRpc -le $requiredSaving -or !$_.PerformanceWithinBudget -or !$_.TailWithinBudget
    }).Count -eq 0) { $decision='HOSTED_STOCK_BRACKETS_WITHIN_BUDGET' }
} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Profile=$spec.Profile; HostClass=if ($PrepareOnly) {'prepare-only'} else {'github-hosted'}
        Spec=$spec; PinnedHead=$product; Tree=$expectedCandidateTree; Aa=$aa; AllStock=$aaAll; Paired=$paired; Cells=$cells.ToArray(); Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}