[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory, [switch]$Verify)

$ErrorActionPreference='Stop'
if (!$IsWindows -or (!$Verify -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'))) {
    throw 'Local use is functional verification only.'
}
$root=(Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$out=[IO.Path]::GetFullPath($OutputDirectory)
$base='a4b531abf89eadcb19badc6bdf35660e1ffd8bd7'
$product='64d28e272397a310c40d3e65fff63eaf84dab953'
$tree='d6c4837f3e8776cce020e92f2a43277d89eaea07'
$validation=git -C $root rev-parse HEAD
if ($LASTEXITCODE -or (!$Verify -and $validation -cne $env:GITHUB_SHA)) { throw 'Wrong validation checkout.' }
$combined = '8deaaf86302cb7900d4c925b42f276c8971acb4a'
git -C $root merge-base --is-ancestor $combined $validation
if ($LASTEXITCODE -or (git -C $root rev-parse "$combined^1") -cne $base -or
    (git -C $root rev-parse "$combined^2") -cne $product -or (git -C $root rev-parse "$combined^{tree}") -cne $tree) {
    throw 'Wrong exact #1136 integration tree.'
}
$mode='retry-custom-backoff-named-admit'
$fixture='test/SharpLink.LocalAllocation'
$fixtureFiles=@('Program.cs','Workload.cs','Workers.cs','NarrowCadence.cs','SharpLink.LocalAllocation.csproj')
$expectedFiles=@('.github/workflows/temporary-r05-owned-delay-held-listener.yml',
    'eng/perf/r05-held-stock/Run-HeldPair.ps1','eng/perf/r05-held-stock/Peer-Control.ps1','eng/perf/r05-held-stock/WindowsPerfNative.cs')
$expectedFiles+=@($fixtureFiles|ForEach-Object {"$fixture/$_"})
$actual=@(git -C $root diff --name-only $combined $validation)
if ($LASTEXITCODE -or (Compare-Object $expectedFiles $actual -CaseSensitive)) { throw 'Product or CI changed in the fixture commit.' }
git -C $root diff --exit-code $validation -- .
if ($LASTEXITCODE) { throw 'The executing fixture has tracked edits.' }

$stock="$out-stock"
$archive="$out-stock.tar"
foreach ($path in @($out,$stock,$archive)) {
    if (Test-Path -LiteralPath $path) { throw "Preserve the existing receipt: $path" }
}
foreach ($path in @($out,$stock)) { [void][IO.Directory]::CreateDirectory($path) }
Add-Type -Path (Join-Path $PSScriptRoot 'WindowsPerfNative.cs')
. (Join-Path $PSScriptRoot 'Peer-Control.ps1')

[uint64]$available=[Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64()
$topology=$null
if ($Verify) {
    $topology=[WindowsPerfNative]::Topology()
    $l3=@($topology|Where-Object {$_.Type -eq 'Cache' -and $_.Level -eq 3}|Sort-Object Mask)
    $cores=@($topology|Where-Object Type -EQ Core)
    if ($l3.Count -ne 2 -or $cores.Count -ne 16 -or @($topology|Where-Object Group -NE 0).Count) {
        throw 'Local verification expects the existing two-CCD workstation.'
    }
    function Role-Mask([uint64]$ccd) {
        $onCcd=@($cores|Where-Object {($_.Mask -band $ccd) -eq $_.Mask}|Sort-Object Mask)
        if ($onCcd.Count -ne 8) { throw 'Expected eight physical cores per CCD.' }
        [uint64]$m=0
        foreach ($core in ($onCcd|Select-Object -First 4)) {
            $bits=@(0..31|Where-Object {$core.Mask -band ([uint64]1 -shl $_)})
            if ($bits.Count -ne 2) { throw 'Unexpected local SMT layout.' }
            $m=$m -bor ([uint64]1 -shl $bits[0])
        }
        $m
    }
    [uint64]$serverMask=Role-Mask $l3[0].Mask
    [uint64]$clientMask=Role-Mask $l3[1].Mask
    $cpuCount=4
}
else {
    $bits=@(0..62|Where-Object {$available -band ([uint64]1 -shl $_)}|Select-Object -First 4)
    if ($bits.Count -ne 4) { throw 'The hosted role split needs four available vCPUs.' }
    [uint64]$serverMask=([uint64]1 -shl $bits[0]) -bor ([uint64]1 -shl $bits[2])
    [uint64]$clientMask=([uint64]1 -shl $bits[1]) -bor ([uint64]1 -shl $bits[3])
    $cpuCount=2
}
if (($serverMask -band $clientMask) -or (($serverMask -bor $clientMask) -band $available) -ne ($serverMask -bor $clientMask)) {
    throw 'The two role masks must be disjoint and permitted on this host.'
}
$env:DOTNET_PROCESSOR_COUNT=[string]$cpuCount
$env:DOTNET_TieredCompilation='0'
$plan=[ordered]@{
    Concurrency=24; BackoffMs=5; Attempts=2; PeriodUs=32000; CalibrationGroups=512; WarmGroups=128
    MinSpacingFraction=0.90; OverrunFraction=0.005; MaxDebtFraction=0.01; RateTolerance=0.01
    TargetCpuSecondsPerWindow=10.0; MinCpuSecondsPerOrderRole=12; QpsTolerance=0.03; CpuTolerance=0.03
    P99Tolerance=0.05; P999Tolerance=0.10; CalibrationBatchP995Fraction=0.82
}
$data=[ordered]@{
    Status='START'; Base=$base; Product=$product; Combined=$combined; Tree=$tree; Validation=$validation
    Mode=$mode; Scope='Held stock listener per board, separate prepared TCP clients, c24 and two wire attempts'
    SDK=(dotnet --version); Image=$env:ImageVersion; Environment=$env:RUNNER_ENVIRONMENT; FunctionalOnly=[bool]$Verify
    Plan=$plan; ClientMask=$clientMask; ServerMask=$serverMask; Topology=$topology
    Cells=[ordered]@{}; Boards=[ordered]@{}; Gates=[ordered]@{}; Error=$null
}

function Save {
    ConvertTo-Json $data -Depth 14 | Set-Content -LiteralPath (Join-Path $out 'summary.json') -Encoding utf8
}

function Read-Turn($files,[string]$label,[string]$role,[string]$kind,[int]$groups) {
    $cm=Get-Content -LiteralPath $files.Client -Raw|ConvertFrom-Json
    $sm=Get-Content -LiteralPath $files.Server -Raw|ConvertFrom-Json
    $c=$cm.Meta;$s=$sm.Meta
    $x=$cm.Windows[0];$y=$sm.Windows[0]
    $n=$groups*$plan.Concurrency
    $attempts=$n*$plan.Attempts
    if ($c.Runtime -ne '10.0.15' -or $s.Runtime -ne '10.0.15' -or $c.Pid -eq $s.Pid -or
        $c.Mask -ne $clientMask -or $s.Mask -ne $serverMask -or $c.Processors -ne $cpuCount -or $s.Processors -ne $cpuCount -or
        $c.Concurrency -ne $plan.Concurrency -or $s.Concurrency -ne $c.Concurrency -or $c.CallsPerBatch -ne $plan.Concurrency -or
        $c.Mode -ne $mode -or $s.Mode -ne $mode -or !$c.Timed -or !$s.Timed -or $c.WarmCallerToken -or
        $c.CountingClock -or $c.FailuresPerCall -ne 1 -or $s.FailuresPerCall -ne 1 -or
        !$c.NamedEndpoint -or !$s.NamedEndpoint -or $c.PhysicalSession -ne $s.PhysicalSession -or
        [guid]$c.PhysicalSession -eq [guid]::Empty -or $c.LocalEndPoint -ne $s.RemoteEndPoint -or
        $s.LocalEndPoint -ne $c.RemoteEndPoint -or $x.Kind -ne $kind -or $y.Kind -ne $kind -or !$x.Valid -or !$y.Valid -or
        $x.Completed -ne $n -or $x.Success -ne $n -or $y.Expected -ne $n -or $y.Service.Calls -ne $attempts -or
        $y.Service.FailedFirst -ne $n -or $x.Policy.Calls -ne $n -or $x.Policy.Bad -ne 0 -or
        $x.Admission.Acquired -ne $attempts -or $x.Admission.Reported -ne $attempts -or $x.Admission.RemoteFailed -ne $n -or
        $c.Frequency -ne $s.Frequency -or $c.Frequency -le 0) {
        throw "Wrong prepared session, true Retry counts or drain: $label ($($x.Error))"
    }
    $profile=[ordered]@{}
    foreach ($key in 'Runtime','Framework','Protocol','Capabilities','ServerGC','RuntimeProfile','MeterInstruments','Tiering') {
        $profile[$key]=@($c.$key,$s.$key)
    }
    $cell=[ordered]@{
        Role=$role; Kind=$kind; Profile=$profile; Session=$c.PhysicalSession; ClientPid=$c.Pid; ServerPid=$s.Pid; Listener=$s.LocalEndPoint
        N=$n; WireAttempts=$y.Service.Calls; Reports=$x.Admission.Reported; PolicyCalls=$x.Policy.Calls; BackoffObservedAtServer=$y.Service.BackoffSeen
    }
    if ($kind -eq 'verify') {
        if ($x.Raw -or $y.Raw -or $x.Audit -or $x.Latency) { throw "Functional mode captured a performance sample: $label" }
        return $cell
    }
    if ($kind -ne 'measured') { return $cell }

    $a=$x.Audit
    $interval=[long][Math]::Floor($c.Frequency*$plan.PeriodUs/1e6)
    if ($x.Latency.Count -ne $n -or $a.Releases -ne $groups -or $a.Interval -ne $interval -or
        $a.MinSpacing -ne [Math]::Floor($plan.MinSpacingFraction*$interval) -or
        @($a.Slips|Where-Object Overrun).Count -ne $a.Overruns -or [long]($a.Slips.Debt|Measure-Object -Sum).Sum -ne $a.Debt -or
        $x.Raw.WallTicks -le 0 -or $x.Raw.CpuTicks -le 0 -or $y.Raw.CpuTicks -le 0 -or
        $x.Raw.CpuTicks -ne ($x.Raw.UserCpuTicks+$x.Raw.KernelCpuTicks) -or
        $y.Raw.CpuTicks -ne ($y.Raw.UserCpuTicks+$y.Raw.KernelCpuTicks) -or
        $x.Latency.P99.Low -le 0 -or $x.Latency.P999.Low -le 0 -or !(Test-Path -LiteralPath $files.Histogram)) {
        throw "Timing denominator, pace audit or sample counts broke: $label"
    }
    $cell.Seconds=$x.Raw.WallTicks/[double]$c.Frequency
    $cell.QPS=$n/$cell.Seconds
    $cell.ClientCpuTicks=$x.Raw.CpuTicks
    $cell.ServerCpuTicks=$y.Raw.CpuTicks
    $cell.CpuSeconds=($x.Raw.CpuTicks+$y.Raw.CpuTicks)/1e7
    $cell.CpuUs=($x.Raw.CpuTicks+$y.Raw.CpuTicks)/10.0/$n
    $cell.ClientCpuUs=$x.Raw.CpuTicks/10.0/$n
    $cell.ServerCpuUs=$y.Raw.CpuTicks/10.0/$n
    $cell.ClientCycles=$x.Raw.Cycles
    $cell.ServerCycles=$y.Raw.Cycles
    $cell.ClientBytes=$x.Raw.Bytes
    $cell.ServerBytes=$y.Raw.Bytes
    $cell.P99=$x.Latency.P99
    $cell.P999=$x.Latency.P999
    $cell.SampleClock=$c.Frequency
    $cell.BatchP995Us=$a.P995Batch*1e6/$c.Frequency
    $cell.Audit=$a
    $cell.Pace=$a.ObservedMinSpacing -ge $a.MinSpacing -and
        $a.Overruns -le $groups*$plan.OverrunFraction -and $a.Debt -le $groups*$interval*$plan.MaxDebtFraction -and
        $a.MaximumWakeLag -le $interval -and [Math]::Abs($cell.QPS/($plan.Concurrency*1e6/$plan.PeriodUs)-1) -le $plan.RateTolerance
    return $cell
}

function Run-Board([string]$name,$roots,$schedule,[int]$windows,[int]$groups,[switch]$Functional) {
    $roles=@($schedule.Values)
    $board=Open-RetryBoard $stock $roots (Join-Path $out $name) $serverMask $mode $groups $plan.PeriodUs $windows $roles -Verify:$Functional -ClientMask $clientMask
    $fixed=[ordered]@{ServerPid=$null;Listener=$null;ClientPids=[ordered]@{};Sessions=[ordered]@{}}
    try {
        foreach ($label in $schedule.Keys) {
            $role=$schedule[$label]
            $kind=if($Functional){'verify'}elseif($label.StartsWith('warm-')){'warmup'}else{'measured'}
            $g=if($kind -eq 'warmup'){$plan.WarmGroups}else{$groups}
            $turn=Invoke-RetryBoardTurn $board $role ([int][Math]::Ceiling($g*$plan.PeriodUs/1e6+28))
            $c=Read-Turn $turn $label $role $kind $g
            if (!$fixed.ServerPid) { $fixed.ServerPid=$c.ServerPid; $fixed.Listener=$c.Listener }
            if ($c.ServerPid -ne $fixed.ServerPid -or $c.Listener -ne $fixed.Listener -or
                ($fixed.Sessions.Contains($role) -and ($c.Session -ne $fixed.Sessions[$role] -or $c.ClientPid -ne $fixed.ClientPids[$role]))) {
                throw "A transport session or held process changed inside $name/$label"
            }
            $fixed.Sessions[$role]=$c.Session; $fixed.ClientPids[$role]=$c.ClientPid
            $data.Cells["$name-$label"]=$c
            Save
            if ($kind -eq 'measured') { Write-Host "$($name)/$($label): $($c.QPS)/s, $($c.CpuUs) us CPU/RPC, pace=$($c.Pace)" }
        }
        Join-RetryBoard $board
        if (@($fixed.Sessions.Values|Sort-Object -Unique).Count -ne $roots.Count -or
            @($fixed.ClientPids.Values|Sort-Object -Unique).Count -ne $roots.Count) { throw "Roles not isolated in $name" }
        $data.Boards[$name]=$fixed
        Save
    }
    finally { Close-RetryBoard $board }
}

function Select-Groups($cal, $plan) {
    $minCpu=($cal.CpuSeconds|Measure-Object -Minimum).Minimum
    if ($minCpu -le 0) { throw 'Stock calibration reported no CPU.' }
    # As in the prior fixture, ten seconds is a planning target, not a new gate.
    # Keep the original duration cap and let the actual two-window CPU floor decide.
    $cap=[int][Math]::Min(3584,128*[Math]::Floor(112000000/$plan.PeriodUs/128))
    [int][Math]::Min($cap,[Math]::Max(1024,128*[Math]::Ceiling($plan.CalibrationGroups*$plan.TargetCpuSecondsPerWindow/($minCpu*128))))
}


function Bound($a,$b) {
    [ordered]@{Low=$b.Low/[double]$a.High;High=$b.High/[double]$a.Low}
}

function Stock-Control($a,$b) {
    $p99=Bound $a.P99 $b.P99
    $p999=Bound $a.P999 $b.P999
    $ratio=$b.CpuUs/$a.CpuUs; $c=$b.ClientCpuUs/$a.ClientCpuUs; $s=$b.ServerCpuUs/$a.ServerCpuUs
    $q=$b.QPS/$a.QPS
    $profile=($a.Profile|ConvertTo-Json -Compress) -ceq ($b.Profile|ConvertTo-Json -Compress)
    $pass=$profile -and $a.Pace -and $b.Pace -and ($a.CpuSeconds+$b.CpuSeconds) -ge $plan.MinCpuSecondsPerOrderRole -and
        [Math]::Abs($ratio-1) -le $plan.CpuTolerance -and [Math]::Abs($c-1) -le $plan.CpuTolerance -and
        [Math]::Abs($s-1) -le $plan.CpuTolerance -and [Math]::Abs($q-1) -le $plan.QpsTolerance -and
        $p99.Low -ge 1-$plan.P99Tolerance -and $p99.High -le 1+$plan.P99Tolerance -and
        $p999.Low -ge 1-$plan.P999Tolerance -and $p999.High -le 1+$plan.P999Tolerance
    [ordered]@{Valid=$pass;MatchedProfile=$profile;CPU=$ratio;ClientCPU=$c;ServerCPU=$s;QPS=$q;P99=$p99;P999=$p999;Pace=($a.Pace -and $b.Pace)}
}

function Sum-Role($a,$b) {
    $n=$a.N+$b.N
    [ordered]@{
        N=$n; CPUUs=($a.CpuSeconds+$b.CpuSeconds)*1e6/$n; CpuSeconds=$a.CpuSeconds+$b.CpuSeconds
        ClientCPU=($a.ClientCpuTicks+$b.ClientCpuTicks)/10.0/$n; ServerCPU=($a.ServerCpuTicks+$b.ServerCpuTicks)/10.0/$n
        QPS=$n/($a.Seconds+$b.Seconds); ClientB=($a.ClientBytes+$b.ClientBytes)/[double]$n; ServerB=($a.ServerBytes+$b.ServerBytes)/[double]$n
    }
}

function Compare-Order($a1,$b1,$a2,$b2) {
    $a=Sum-Role $a1 $a2
    $b=Sum-Role $b1 $b2
    $p99=[Math]::Max((Bound $a1.P99 $b1.P99).High,(Bound $a2.P99 $b2.P99).High)
    $p999=[Math]::Max((Bound $a1.P999 $b1.P999).High,(Bound $a2.P999 $b2.P999).High)
    $cpu=$b.CPUUs/$a.CPUUs; $client=$b.ClientCPU/$a.ClientCPU; $server=$b.ServerCPU/$a.ServerCPU
    $qps=$b.QPS/$a.QPS; $saved=$a.ClientB-$b.ClientB
    $pace=$a1.Pace -and $a2.Pace -and $b1.Pace -and $b2.Pace
    $pa=$a1.Profile|ConvertTo-Json -Compress
    $profile=@($a2,$b1,$b2|Where-Object {($_.Profile|ConvertTo-Json -Compress) -cne $pa}).Count -eq 0
    $pass=$pace -and $profile -and $a.CpuSeconds -ge $plan.MinCpuSecondsPerOrderRole -and $b.CpuSeconds -ge $plan.MinCpuSecondsPerOrderRole -and
        $qps -ge 1-$plan.QpsTolerance -and $cpu -le 1+$plan.CpuTolerance -and $client -le 1+$plan.CpuTolerance -and
        $p99 -le 1+$plan.P99Tolerance -and $p999 -le 1+$plan.P999Tolerance -and $saved -gt 0
    [ordered]@{Valid=$pass;Stock=$a;Candidate=$b;CPU=$cpu;ClientCPU=$client;ServerCPU=$server;QPS=$qps;
        P99Upper=$p99;P999Upper=$p999;ClientSaved=$saved;ServerSaved=$a.ServerB-$b.ServerB;Pace=$pace;MatchedProfile=$profile}
}

try {
    git -C $root archive --format=tar "--output=$archive" $base
    if ($LASTEXITCODE) { throw 'Could not export dev.' }
    tar.exe -xf $archive -C $stock
    if ($LASTEXITCODE) { throw 'Could not extract dev.' }
    [void][IO.Directory]::CreateDirectory((Join-Path $stock $fixture))
    foreach ($file in $fixtureFiles) {
        Copy-Item -LiteralPath (Join-Path $root "$fixture/$file") -Destination (Join-Path $stock "$fixture/$file")
    }
    $roots=[ordered]@{A0=$stock;B0=$root}
    foreach ($role in $roots.Keys) {
        dotnet build (Join-Path $roots[$role] "$fixture/SharpLink.LocalAllocation.csproj") -c Release -m:3 --disable-build-servers --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $out "build-$role.log")|Out-Host
        if ($LASTEXITCODE) { throw "Could not build $role." }
    }
    if ($Verify) {
        Run-Board 'verify' $roots ([ordered]@{'1A'='A0';'1B'='B0';'2A'='A0';'2B'='B0';'3B'='B0';'3A'='A0'}) 2 4 -Functional
        $data.Status='FUNCTIONAL_PASS'
        return
    }

    # Exercise the exact guest binary and real two-attempt shape without sampling.
    Run-Board 'guest-functional' $roots ([ordered]@{'1A'='A0';'1B'='B0';'2A'='A0';'2B'='B0'}) 1 4 -Functional
    $stockRoots=[ordered]@{A0=$stock;C0=$stock}
    $stockTurns=[ordered]@{'warm-A'='A0';'warm-C'='C0';'A'='A0';'C'='C0'}
    Run-Board 'cal' $stockRoots $stockTurns 1 $plan.CalibrationGroups
    $cal=@($data.Cells['cal-A'],$data.Cells['cal-C'])
    if (@($cal|Where-Object {!$_.Pace -or $_.BatchP995Us -gt $plan.PeriodUs*$plan.CalibrationBatchP995Fraction}).Count) {
        $data.Status='STOCK_CALIBRATION_NOT_QUALIFIED'
        return
    }
    $data.Groups=$groups=Select-Groups $cal $plan

    Run-Board 'opening' $stockRoots $stockTurns 1 $groups
    $data.Gates.Opening=Stock-Control $data.Cells['opening-A'] $data.Cells['opening-C']
    if (!$data.Gates.Opening.Valid) {
        $data.Status='OPENING_STOCK_NOT_QUALIFIED'
        return
    }

    $schedule=[ordered]@{'warm-A'='A0';'warm-B'='B0';'AB-A0'='A0';'AB-B0'='B0';'AB-B1'='B0';'AB-A1'='A0';
        'BA-B0'='B0';'BA-A0'='A0';'BA-A1'='A0';'BA-B1'='B0'}
    Run-Board 'paired' $roots $schedule 4 $groups
    $z=$data.Cells
    $data.Gates.StockAB=Stock-Control $z['paired-AB-A0'] $z['paired-AB-A1']
    $data.Gates.StockBA=Stock-Control $z['paired-BA-A0'] $z['paired-BA-A1']
    $data.Gates.ABBA=Compare-Order $z['paired-AB-A0'] $z['paired-AB-B0'] $z['paired-AB-A1'] $z['paired-AB-B1']
    $data.Gates.BAAB=Compare-Order $z['paired-BA-A0'] $z['paired-BA-B0'] $z['paired-BA-A1'] $z['paired-BA-B1']
    $data.Status=if (!$data.Gates.StockAB.Valid -or !$data.Gates.StockBA.Valid) {'BRACKETING_STOCK_NOT_QUALIFIED'}
        elseif (!$data.Gates.ABBA.Valid -or !$data.Gates.BAAB.Valid) {'PAIRED_BUDGET_NOT_QUALIFIED'}
        else {'HOSTED_HELD_LISTENER_PASS'}
}
catch {
    $data.Status='ERROR'; $data.Error=$_.ToString(); throw
}
finally {
    Save
    Write-Host $data.Status
}
