[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('T05')][string]$Lane,
    [switch]$PrepareOnly,
    [string]$OutputBase
)
$ErrorActionPreference = 'Stop'
$hosted = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted' -and $env:RUNNER_OS -eq 'Windows'
if (!$hosted -and !$PrepareOnly) { throw 'Timed peer roles may only run on a GitHub-hosted Windows runner.' }
if (!$OutputBase) { $OutputBase = $env:RUNNER_TEMP }
if (!$OutputBase) { throw 'Set a separate output root for any local build-only check.' }
$root = Join-Path $OutputBase "transport-t05-c1-immediate-stock-$Lane"
if (Test-Path -LiteralPath $root) { throw "Preserve existing receipts: $root" }
$receipts = Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)

$base = '1303378f6b5472841aaeb74bacd8e0aec6898e5a'
$expectedTree = 'a4624cbc921c292089c2c756e341825e7ffca7a4'
$product = 'df0f81d2d67f6b81386c549f02ebf4f61f4b7498'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$patch = Join-Path $PSScriptRoot "$Lane.patch"
$archive = Join-Path $root 'stock.tar'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$spec = [ordered]@{Profile='shm-batch-native1-c1'; Fixture='SharpLink.LocalAllocation'; N=512; Blocks=4; Warmup=512
    C=1; ConfiguredLatencyMs=2; NativeDueMs=1; ClientThreshold=16384; ServerThreshold=1}
$limits = [ordered]@{
    MinDominantDispatch=0.90; MaxFineShareDelta=0.05
    MinMatchedSlices=3; MaxCycleRatio=1.03; MinCycleRatio=0.97
    MinCoarseMixShare=0.65; MinCoarseQuarterShare=0.50; MinFineQuarterShare=0.80; MaxWithinSliceFineShareSpan=0.30; MaxQuarterFineShareDelta=0.15
}
$cells = [Collections.Generic.List[object]]::new()
$paired = @()
$stockCycleSpread = $null
$decision = 'INCOMPLETE'
$failure = $null

function Save-Json($name, $value) {
    ConvertTo-Json -InputObject $value -Depth 19 | Set-Content -LiteralPath (Join-Path $receipts $name) -Encoding utf8
}

function Build-Arm([string]$arm) {
    $label="$arm-audit"
    $path = Join-Path $root $label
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
        & (Join-Path $PSScriptRoot 'Add-NativeAudit.ps1') -Root $path -Arm $arm
        dotnet build (Join-Path $fixture "$($spec.Fixture).csproj") -c Release --disable-build-servers -m:4 --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "build-$label.log") | Write-Host
        if ($LASTEXITCODE -ne 0) { throw "Build $arm failed" }
        $exe = Join-Path $path "$fixture\bin\Release\net10.0\SharpLink.Benchmarks.exe"
        return $exe
    } finally { Pop-Location }
}

function Start-Peer([string]$exe, [string]$role, [string]$folder, [string]$prefix, [string]$mode) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $folder
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in @($role, $spec.Profile, $folder, $prefix, '0', $mode)) { $info.ArgumentList.Add($arg) }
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

function Window-Cadence($w, [string]$role) {
    $v=$w.NativeTimerAudit
    $n=$w.Expected
    if (@($v).Count -lt 75 -or @($v | Where-Object { $_ -lt 0 }).Count) {
        throw "missing monotonic native counters on $role"
    }
    $hist=@($v[10..74])
    $dispatchOrder=@($v | Select-Object -Skip 75)
    $quarters=if($dispatchOrder.Count -ge 4) {
        for($q=0;$q -lt 4;$q++){
            $first=[int][Math]::Floor($q*$dispatchOrder.Count/4.0)
            $end=[int][Math]::Floor(($q+1)*$dispatchOrder.Count/4.0)
            $slice=@($dispatchOrder[$first..($end-1)])
            [pscustomobject]@{Fine=@($slice|Where-Object {$_ -lt 4}).Count/[double]$slice.Count
                Coarse=@($slice|Where-Object {$_ -ge 8}).Count/[double]$slice.Count}
        }
    }
    $fin=($hist[0..3] | Measure-Object -Sum).Sum
    $coarse=($hist[8..64] | Measure-Object -Sum).Sum
    $all=($hist | Measure-Object -Sum).Sum
    $fineShare=if($all){$fin/[double]$all}else{0.0}
    $coarseShare=if($all){$coarse/[double]$all}else{0.0}
    $rank=[Math]::Ceiling($all*0.5)
    $total=0
    $median=0
    for ($i=0;$i -lt 65;$i++){
        $total += $hist[$i]
        if ($total -ge $rank) {$median=$i;break}
    }
    $fineStats=$quarters.Fine|Measure-Object -Minimum -Maximum
    $mode=if(@($quarters).Count -ne 4 -or $fineStats.Maximum-$fineStats.Minimum -gt $limits.MaxWithinSliceFineShareSpan) {
        'transition'
    }elseif($fineShare -ge $limits.MinDominantDispatch -and $fineStats.Minimum -ge $limits.MinFineQuarterShare) {
        'fine'
    }elseif($coarseShare -ge $limits.MinCoarseMixShare -and ($quarters.Coarse|Measure-Object -Minimum).Minimum -ge $limits.MinCoarseQuarterShare) {
        'coarse-mixture'
    }else{'transition'}
    [pscustomobject]@{
        Role=$role;NativeOne=$v[0];NativeOther=$v[1];PumpOne=$v[2];PumpOther=$v[3];PumpImmediate=$v[4]
        ProducerAll=$v[5];ProducerPositive=$v[9];Installs=$v[8];DroppedBeforeLower=$v[6];WinsBeforeUpper=$v[7]
        Completed=$n;FineShare=$fineShare;CoarseShare=$coarseShare;MedianMsBucket=$median;DispatchCounts=$hist
        Mode=$mode;Quarters=@($quarters)
        Valid=($v[0] -eq $n -and $v[2] -eq $n -and $all -eq $n -and $dispatchOrder.Count -eq $n -and
            $v[1] -eq 0 -and $v[3] -eq 0 -and $v[4] -eq 0 -and $v[5] -eq 0 -and
            $v[6] -eq 0 -and $v[7] -eq 0 -and $v[8] -eq $n -and $v[9] -eq 0)
    }
}

# This stock role must release directly from its one-byte threshold and must
# never arm the timed wait, win expiry, or use the timed producer path.
function Server-ImmediateWitness($w) {
    $v=@($w.NativeTimerAudit)
    [pscustomobject]@{
        Role='server'; Mode='immediate-threshold'; TimerCounterLength=$v.Count
        NativeOne=$v[0]; NativeOther=$v[1]; PumpOne=$v[2]; PumpOther=$v[3]
        PumpImmediate=$v[4]; ProducerAll=$v[5]; Installs=$v[8]
        Valid=($v.Count -eq 75 -and @($v | Where-Object { $_ -ne 0 }).Count -eq 0)
    }
}

# The peers share Stopwatch's system QPC. There is no per-call cross-process
# handshake or trace-derived gating of the timer in the measured binaries.
function Test-Physical($client, $server, [int]$n) {
    $offer=@($client.Offers)
    $cf=@($client.PhysicalFlushes)
    $sf=@($server.PhysicalFlushes)
    $bad=0
    $crossed=0
    if ($offer.Count -eq $n -and $cf.Count -eq $n -and $sf.Count -eq $n) {
        for($j=0;$j -lt $n;$j++) {
            if ($offer[$j] -le 0 -or $cf[$j] -lt $offer[$j] -or $sf[$j] -lt $offer[$j]) {$bad++}
            if ($j -lt $n-1 -and ($cf[$j] -ge $offer[$j+1] -or $sf[$j] -ge $offer[$j+1])) {$crossed++}
        }
    }
    [pscustomobject]@{
        Offers=$offer.Count;ClientFlushes=$cf.Count;ServerFlushes=$sf.Count
        BeforeOwnOffer=$bad;CrossedNextOffer=$crossed
        Valid=($offer.Count -eq $n -and $cf.Count -eq $n -and $sf.Count -eq $n -and $bad -eq 0 -and $crossed -eq 0)
    }
}

function Test-DispatchMatch($a,$x) {
    if (!$a.Valid -or !$x.Valid -or $a.Mode -ne $x.Mode -or $a.Mode -eq 'transition' -or
        [Math]::Abs($a.FineShare-$x.FineShare) -gt $limits.MaxFineShareDelta) {return $false}
    for($q=0;$q -lt 4;$q++){
        if ([Math]::Abs($a.Quarters[$q].Fine-$x.Quarters[$q].Fine) -gt $limits.MaxQuarterFineShareDelta) {return $false}
    }
    return $true
}

function Compare-Natural($a,$x,[string]$order) {
    $rows=@(for($i=0;$i -lt $spec.Blocks;$i++){
        $aa=$a.Blocks[$i]; $xx=$x.Blocks[$i]
        $pure=$aa.Physical.Valid -and $xx.Physical.Valid -and $aa.ClientCadence.Valid -and $xx.ClientCadence.Valid -and
            $aa.ServerCadence.Valid -and $xx.ServerCadence.Valid
        $match=$pure -and (Test-DispatchMatch $aa.ClientCadence $xx.ClientCadence)
        [pscustomobject]@{
            Index=$aa.Index;Pure=$pure;Matched=$match;Completed=$aa.Completed
            StockClientCycles=$aa.ClientCycles;CandidateClientCycles=$xx.ClientCycles
            StockServerCycles=$aa.ServerCycles;CandidateServerCycles=$xx.ServerCycles
        }
    })
    $qualified=@($rows|Where-Object Matched)
    $aSum=($qualified.StockClientCycles | Measure-Object -Sum).Sum
    $xSum=($qualified.CandidateClientCycles | Measure-Object -Sum).Sum
    $asSum=($qualified.StockServerCycles | Measure-Object -Sum).Sum
    $xsSum=($qualified.CandidateServerCycles | Measure-Object -Sum).Sum
    $n=($qualified.Completed | Measure-Object -Sum).Sum
    [pscustomobject]@{
        Order=$order;Rows=$rows;Pure=@($rows|Where-Object Pure).Count;Matched=$qualified.Count
        StockClientCyclesPerRpc=if($n){$aSum/[double]$n}else{$null}
        ClientCycleRatio=if($aSum){$xSum/[double]$aSum}else{$null}
        ServerCycleRatio=if($asSum){$xsSum/[double]$asSum}else{$null}
        BothCycleRatio=if($aSum+$asSum){($xSum+$xsSum)/[double]($aSum+$asSum)}else{$null}
    }
}

function Invoke-Cell([string]$clientExe,[string]$stockServerExe,[string]$name,[ValidateSet('A','X')][string]$case) {
    $folder = Join-Path $receipts $name
    [void][IO.Directory]::CreateDirectory($folder)
    $prefix = 'Local\SharpLinkHostedImmediateStockC1-' + [guid]::NewGuid().ToString('N') + '-'
    $s = $null; $c = $null
    try {
        $s = Start-Peer $stockServerExe server $folder $prefix 'hosted-role-diag'
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(25)
        while (!(Test-Path -LiteralPath (Join-Path $folder 'endpoint.txt'))) {
            if ($s.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline) { throw "$name server did not become ready" }
            Start-Sleep -Milliseconds 35
        }
        $c = Start-Peer $clientExe client $folder $prefix 'hosted-role-diag'
        if (!$c.WaitForExit(300000)) {
            $last = (Get-Content -LiteralPath (Join-Path $folder 'client.progress.txt') -ErrorAction SilentlyContinue)
            throw "$name client exceeded 300s; client progress: $last"
        }
        if ($c.ExitCode -ne 0) { throw "$name client exited with code $($c.ExitCode)" }
        if (!$s.WaitForExit(15000)) { throw "$name server did not drain and exit after the client" }
        if ($s.ExitCode -ne 0) { throw "$name server exited with code $($s.ExitCode)" }
        $cp = $c.Id; $sp = $s.Id
    } finally {
        try { Dispose-Peer $c } finally { Dispose-Peer $s }
    }

    $cj = Get-Content -Raw -LiteralPath (Join-Path $folder 'client.json') | ConvertFrom-Json
    $sj = Get-Content -Raw -LiteralPath (Join-Path $folder 'server.json') | ConvertFrom-Json
    $link = Get-Content -Raw -LiteralPath (Join-Path $folder 'endpoint.txt')
    $blockCount = $spec.Blocks
    $expected = @('cold','warmup','warm-control','warm-injection','control','injection') + @(1..$blockCount | ForEach-Object { "raw-$_" })
    if ($cj.Meta.Pid -ne $cp -or $sj.Meta.Pid -ne $sp -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        $cj.SystemClock -ne $true -or $sj.SystemClock -ne $true -or
        $cj.PositiveItem -ne ($case -eq 'X') -or $sj.PositiveItem -ne $false -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        $cj.Meta.Mask -ne $sj.Meta.Mask -or $cj.Meta.Processors -ne $sj.Meta.Processors -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        $cj.Meta.BatchSizeThreshold -ne $spec.ClientThreshold -or $sj.Meta.BatchSizeThreshold -ne $spec.ServerThreshold -or
        ($cj.Windows.Kind -join ',') -ne ($expected -join ',') -or ($sj.Windows.Kind -join ',') -ne ($expected -join ',') -or
        $cj.Windows[1].Success -ne $spec.Warmup -or $sj.Windows[1].Handler.Calls -ne $spec.Warmup -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            $_.BatchMaxLatencyMs -ne $spec.ConfiguredLatencyMs -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $n=$spec.N
    $hz=$cj.Meta.Frequency
    $blocks = for($i=1;$i -le $blockCount;$i++){
        $a=$cj.Windows[5+$i];$b=$sj.Windows[5+$i]
        if ($a.Kind -ne "raw-$i" -or $b.Kind -ne "raw-$i" -or $a.Success -ne $n -or
            $b.Handler.Calls -ne $n -or $a.Expected -ne $n -or $b.Expected -ne $n -or
            $a.LogicalTicks -le 0 -or !$a.Raw.Final.SharedMemoryReadWait -or !$b.Raw.Final.SharedMemoryReadWait -or
            $a.CpuCycles -le 0 -or $b.CpuCycles -le 0) {
            throw "$name raw-$i missing exact successful completions, SHM drain, or process cycles"
        }
        [pscustomobject]@{
            Index=$i;Completed=$n;LogicalTicks=$a.LogicalTicks;ClientCpuTicks=$a.Raw.CpuTicks;ServerCpuTicks=$b.Raw.CpuTicks
            ClientCycles=$a.CpuCycles;ServerCycles=$b.CpuCycles
            ClientBytes=$a.Raw.Bytes;ServerBytes=$b.Raw.Bytes;AfterLogicalBytes=$a.Raw.TailBytes+$b.Raw.TailBytes
            ClientCadence=Window-Cadence $a client;ServerCadence=Server-ImmediateWitness $b
            Physical=Test-Physical $a $b $n
        }
    }
    [pscustomobject]@{
        Cell=$name;Case=$case;DiagnosticOnly=$true;Runtime=$cj.Meta.Runtime;Mask=$cj.Meta.Mask;Processors=$cj.Meta.Processors
        Frequency=$hz;Blocks=@($blocks);SystemClock=$cj.SystemClock;PositiveItems=@($cj.PositiveItem,$sj.PositiveItem)
    }
}

try {
    $tree=(git -C $repo rev-parse "$base^{tree}")
    if ($LASTEXITCODE -ne 0 -or $tree -ne $expectedTree){throw 'The exact #1105 parent tree changed'}
    Save-Json 'host.json' ([ordered]@{
        Scope=if ($hosted) {'GitHub-hosted Windows diagnostic only; mixed runtime on one real SHM session'} else {'Build-only preflight'}
        Lane=$Lane;Base=$base;ParentTree=$tree;ExactPRHead=$product;SourceHead=(git -C $repo rev-parse HEAD)
        Spec=$spec;Limits=$limits;RunId=$env:GITHUB_RUN_ID;RunAttempt=$env:GITHUB_RUN_ATTEMPT
        RunnerName=$env:RUNNER_NAME;ImageOS=$env:ImageOS;ImageVersion=$env:ImageVersion;Sdk=(dotnet --version)
        PerfOrder='AX then XA; A = stock/stock, X = candidate client/stock server; server uses threshold 1 in both. Both roles audited; no fault or timing hook.'
        Audit='c1 only. Client: exactly one actual install, natural 1ms winner and released physical flush per RPC, zero producer wakes. Stock server: one immediate threshold release per RPC and zero timed-arm counters. QPC proves both releases before every following offer. Matched client cadence still requires the original category, fine share and quarter limits. Not c8 qualification.'
        Measure='QueryProcessCycleTime per peer is the role localization measure, not converted into time. Keep TotalProcessorTime only as a diagnostic because the first stock run gave empty interior deltas.'

    })
    git -C $repo diff --quiet c9af29b8a3d84d80bbbb51cf3b059dc8e380cca1 HEAD -- eng/perf/1001-t05-positive-timer/T05.patch
    if ($LASTEXITCODE -ne 0){throw 'The validated exact product patch changed'}
    git -C $repo diff --quiet $base HEAD -- src test/SharpLink.UnitTests
    if ($LASTEXITCODE -ne 0){throw 'Fixture changes stock product or existing unit tests'}
    git -C $repo archive --format=tar -o $archive $base
    if ($LASTEXITCODE -ne 0) {throw 'Cannot export exact parent tree'}
    $a=Build-Arm A; $b=Build-Arm B
    if ($PrepareOnly) {$decision='PREPARE_OK';return}
    $cells.Add((Invoke-Cell $a $a '01-AX-A' A))
    $cells.Add((Invoke-Cell $b $a '01-AX-X' X))
    $cells.Add((Invoke-Cell $b $a '02-XA-X' X))
    $cells.Add((Invoke-Cell $a $a '02-XA-A' A))
    $paired=@((Compare-Natural $cells[0] $cells[1] AX), (Compare-Natural $cells[3] $cells[2] XA))
    $decision='HOSTED_NATURAL_CADENCE_UNMATCHED'
    if (@($paired|Where-Object {$_.Pure -lt $limits.MinMatchedSlices}).Count) {
        $decision='HOSTED_NATURAL_EXPOSURE_OR_PHYSICAL_DRAIN_MISMATCH'
    }elseif(@($paired|Where-Object {$_.Matched -lt $limits.MinMatchedSlices}).Count -eq 0) {
        $stockCycleSpread=([Math]::Max($paired[0].StockClientCyclesPerRpc,$paired[1].StockClientCyclesPerRpc) /
            [Math]::Min($paired[0].StockClientCyclesPerRpc,$paired[1].StockClientCyclesPerRpc))
        if ($stockCycleSpread -gt $limits.MaxCycleRatio) {$decision='HOSTED_NATURAL_STOCK_CYCLE_SPREAD'}
        elseif (@($paired|Where-Object {$_.ClientCycleRatio -gt $limits.MaxCycleRatio}).Count -eq 2) {
            $decision='HOSTED_NATURAL_CLIENT_CYCLE_RISE_BOTH_ORDERS'
        }elseif (@($paired|Where-Object {$_.ClientCycleRatio -lt $limits.MinCycleRatio}).Count -eq 2) {
            $decision='HOSTED_NATURAL_CLIENT_CYCLE_REDUCTION_BOTH_ORDERS'
        }elseif (@($paired|Where-Object {$_.ClientCycleRatio -gt $limits.MaxCycleRatio -or $_.ClientCycleRatio -lt $limits.MinCycleRatio}).Count) {
            $decision='HOSTED_NATURAL_CLIENT_CYCLE_ORDER_DEPENDENT'
        }else {$decision='HOSTED_NATURAL_CLIENT_CYCLES_WITHIN_3PCT'}
    }

} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Profile=$spec.Profile; HostClass=if ($hosted) {'github-hosted'} else {'prepare-only'}
        Cells=$cells.ToArray(); Paired=$paired; StockCycleSpread=$stockCycleSpread; Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}
