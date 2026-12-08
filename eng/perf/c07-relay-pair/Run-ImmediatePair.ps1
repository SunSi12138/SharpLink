param(
    [ValidateSet('observer','enqueue')][string]$Pair='observer',
    [switch]$FunctionalOnly,
    [string]$ReceiptRoot
)
$ErrorActionPreference='Stop'
if (!$IsWindows -or (!$FunctionalOnly -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'))) {
    throw 'Timed pairing is for GitHub-hosted Windows only; local verification produces no performance readings.'
}
if ($FunctionalOnly -and !$ReceiptRoot) { throw 'Specify a separate functional evidence directory.' }
$root=(Get-Location).Path
$buildRoot=Join-Path ([IO.Path]::GetTempPath()) ("sl-c07-$Pair-"+[Guid]::NewGuid().ToString('N'))
$out=if($ReceiptRoot){[IO.Path]::GetFullPath($ReceiptRoot)}else{Join-Path $env:RUNNER_TEMP "c07-immediate-$Pair"}
$fixture='test/SharpLink.LocalAllocation'
$exeRelative="$fixture/bin/Release/net10.0/SharpLink.Benchmarks.exe"
$mode='single-untimed-admit'
$refs=if($Pair -eq 'observer'){
    [ordered]@{A0='3602cabd4bf964d7395ef88f0cc90c785f9f271c';B0='5edcada32a43627a58f457888745585c7b1d6caa'}
}else{
    [ordered]@{A0='5edcada32a43627a58f457888745585c7b1d6caa';B0='095736dbf8fa48a8df83d647330a39eff9a8085c'}
}
$shape=if($Pair -eq 'observer'){
    @{A0='stock';B0='pooled-delegate'}
}else{
    @{A0='pooled-delegate';B0='direct-queue'}
}
$turns=[ordered]@{A1='A0';A2='A0';A3='A0';B1='B0';B2='B0';A4='A0';B3='B0';B4='B0'}
$plan=[ordered]@{
    Concurrency=24; CallsPerBatch=192; AttemptsPerCall=1; ServerConcurrencyLimit=64; ServerQueueCapacity=0
    CalibrationPeriodsUs=@(16000); CalibrationGroups=1024; MaxWindowSeconds=64; AbsoluteMaxWakeUs=12000
    MinCpuEachPeerSeconds=6; MinCpuCombinedSeconds=16
    RateTolerance=0.01; CpuTolerance=0.03; TailTolerance=0.05
    OverrunFraction=0.005; MaxDebtFraction=0.01; MinSpacingFraction=0.90
    MeasuredTurns=$turns; FirstOrder=@('A3','B1'); ReverseOrder=@('B2','A4')
}
[void][IO.Directory]::CreateDirectory($out)
$data=[ordered]@{Status='START'; Profile='hosted-immediate-c24-12k'; Pair=$Pair; Branches=$refs; ExpectedObservers=$shape; ServerSource=$refs.A0
    Scope='Concurrent named TCP; client admission enabled, stock server concurrency admission configured to pass immediately.'
    Validation=(git rev-parse HEAD); SDK=(dotnet --version); GuestImage=$env:ImageVersion; Plan=$plan
    FunctionalOnly=[bool]$FunctionalOnly; Cells=[ordered]@{}; Calibrations=@(); Error=$null
}
$trees=[ordered]@{A0=(Join-Path $buildRoot 'stock');B0=(Join-Path $buildRoot 'candidate')}
. (Join-Path $PSScriptRoot 'Peer-Control.ps1')

function Save {
    ConvertTo-Json $data -Depth 18 | Set-Content -LiteralPath (Join-Path $out 'summary.json') -Encoding utf8
}
function Read-Window([string]$label, [string]$clientRole, $files, [string]$kind, [int]$groups, [int]$period, $original){
    $d=Join-Path $out $label
    [void][IO.Directory]::CreateDirectory($d)
    Copy-Item -LiteralPath $files.Client -Destination (Join-Path $d 'client.json')
    Copy-Item -LiteralPath $files.Server -Destination (Join-Path $d 'server.json')
    if($kind -eq 'measured'){Copy-Item -LiteralPath $files.Histogram -Destination (Join-Path $d 'latency.histogram.bin')}
    $cm=Get-Content -LiteralPath $files.Client -Raw|ConvertFrom-Json
    $sm=Get-Content -LiteralPath $files.Server -Raw|ConvertFrom-Json
    $c=$cm.Meta; $s=$sm.Meta
    $x=$cm.Windows[0];$y=$sm.Windows[0]
    $n=$groups*$plan.CallsPerBatch
    if($c.Observer -ne $shape[$clientRole] -or $s.Observer -ne $shape.A0 -or
       $c.ExecutablePath -ne (Join-Path $trees[$clientRole] $exeRelative) -or $s.ExecutablePath -ne (Join-Path $trees.A0 $exeRelative) -or
       !$c.ConfiguredImmediate -or !$s.ConfiguredImmediate -or $c.Timed -or $s.Timed -or
       !$c.NamedEndpoint -or !$s.NamedEndpoint -or $c.CountingClock -or $c.FailuresPerCall -ne 0 -or
       $c.Pid -eq $s.Pid -or $c.Mask -ne $clientMask -or $s.Mask -ne $serverMask -or
       $c.Processors -ne $clientCpuCount -or $s.Processors -ne $serverCpuCount -or
       $c.Mode -ne $mode -or $s.Mode -ne $mode -or
       $c.Concurrency -ne $plan.Concurrency -or $s.Concurrency -ne $plan.Concurrency -or
       $c.CallsPerBatch -ne $plan.CallsPerBatch -or $s.CallsPerBatch -ne $plan.CallsPerBatch -or
       $c.Runtime -ne '10.0.15' -or $s.Runtime -ne '10.0.15' -or $c.Tiering -ne '0' -or $s.Tiering -ne '0' -or
       $c.PhysicalSession -ne $s.PhysicalSession -or $c.PhysicalSession -eq [Guid]::Empty.ToString() -or
       $c.LocalEndPoint -ne $s.RemoteEndPoint -or $s.LocalEndPoint -ne $c.RemoteEndPoint -or
       !$x.Valid -or !$y.Valid -or $x.Kind -ne $kind -or $y.Kind -ne $kind -or
       $x.Completed -ne $n -or $x.Success -ne $n -or $y.Expected -ne $n -or $y.Service.Calls -ne $n -or
       $x.Admission.Acquired -ne $n -or $x.Admission.Reported -ne $n -or $x.Admission.RemoteFailed -ne 0 -or
       $x.Policy.Calls -ne 0 -or ($n -gt 0 -and $x.ClientPending -lt 0.90*$n)) {
        throw "Wrong peer, missing immediate pass, genuine suspension, single wire request/report, or physical drain: $label"
    }
    $profile=[ordered]@{}
    foreach($key in 'Runtime','Framework','Protocol','Capabilities','ServerGC','RuntimeProfile','MeterInstruments','Tiering'){
        $profile[$key]=@($c.$key,$s.$key)
    }
    if($original -and ($c.PhysicalSession -ne $original.Session -or $c.Pid -ne $original.ClientPid -or
        $s.Pid -ne $original.ServerPid -or $s.LocalEndPoint -ne $original.Listener -or
        (ConvertTo-Json $profile -Compress) -cne (ConvertTo-Json $original.Profile -Compress))){
        throw "Listener, negotiated profile, or warmed client replaced: $label"
    }
    $receipt=[ordered]@{ClientRole=$clientRole;Observer=$c.Observer;Session=$c.PhysicalSession;Profile=$profile
        ClientPid=$c.Pid;ServerPid=$s.Pid;Listener=$s.LocalEndPoint;N=$n;ClientPending=$x.ClientPending
        Wire=$y.Service.Calls;Reports=$x.Admission.Reported;PeriodUs=$period;Hz=$c.Frequency;ValidPace=$null}
    if($kind -eq 'verify'){
        if($null -ne $x.Raw -or $null -ne $y.Raw -or $null -ne $x.Audit -or $null -ne $x.Latency){
            throw 'Functional verification unexpectedly recorded performance.'
        }
        if(($c.Observer -eq 'stock' -and $c.RelayWitness -ne 0) -or
           ($c.Observer -ne 'stock' -and $c.RelayWitness -le 0)){
            throw 'The functional immediate control did not exercise the actual pending relay.'
        }
        $receipt.RelayWitness=$c.RelayWitness
        return $receipt
    }
    if($kind -ne 'measured'){return $receipt}
    $a=$x.Audit
    $interval=[long][Math]::Floor($c.Frequency*$period/1e6)
    if($a.Releases -ne $groups -or $a.Interval -ne $interval -or $a.MinSpacing -ne [Math]::Floor($plan.MinSpacingFraction*$interval) -or
       @($a.Slips|Where-Object Overrun).Count -ne $a.Overruns -or
       [long]($a.Slips.Debt|Measure-Object -Sum).Sum -ne $a.Debt -or
       $x.Latency.Count -ne $n -or $x.Raw.Cycles -le 0 -or $y.Raw.Cycles -le 0 -or
       $x.Raw.CpuTicks -ne ($x.Raw.UserCpuTicks+$x.Raw.KernelCpuTicks) -or
       $y.Raw.CpuTicks -ne ($y.Raw.UserCpuTicks+$y.Raw.KernelCpuTicks)){
        throw "Pace, histogram or CPU did not reconcile: $label"
    }
    $wall=$x.LogicalTicks/[double]$c.Frequency
    $target=$plan.CallsPerBatch*1e6/$period
    $qps=$n/$wall
    $receipt.Pace=[ordered]@{NoCatchUp=$a.ObservedMinSpacing -ge $a.MinSpacing
        Overruns=$a.Overruns -le $groups*$plan.OverrunFraction
        Debt=$a.Debt -le $groups*$interval*$plan.MaxDebtFraction
        WorstWake=$a.MaximumWakeLag -le [Math]::Floor($c.Frequency*$plan.AbsoluteMaxWakeUs/1e6)
        Rate=[Math]::Abs($qps/$target-1) -le $plan.RateTolerance}
    $receipt.ValidPace=$false -notin $receipt.Pace.Values
    $receipt.QPS=$qps; $receipt.TargetQPS=$target; $receipt.Wall=$wall
    $receipt.ClientCPU=$x.Raw.CpuTicks/(10.0*$n); $receipt.ServerCPU=$y.Raw.CpuTicks/(10.0*$n)
    $receipt.ClientSec=$x.Raw.CpuTicks/1e7; $receipt.ServerSec=$y.Raw.CpuTicks/1e7
    $receipt.ClientCycles=$x.Raw.Cycles/[double]$n; $receipt.ServerCycles=$y.Raw.Cycles/[double]$n
    $receipt.ClientB=$x.Raw.Bytes/[double]$n; $receipt.ServerB=$y.Raw.Bytes/[double]$n
    $data.Cells[$label]=$receipt
    $receipt.Tail=TailQuantiles @($label) $n
    Write-Host ("{0} {1}: {2:F1}/s; CPU {3:F2}/{4:F2} us; pace {5}" -f $Pair,$label,$qps,$receipt.ClientCPU,$receipt.ServerCPU,$receipt.ValidPace)
    Save
    $receipt
}
function TailQuantiles([string[]]$labels,[int]$N) {
    # Same on-disk buckets as LatencyHistogram.cs; merge counts, never average quantiles.
    $bins = [long[]]::new(56*256)
    foreach ($label in $labels) {
        $path = Join-Path $out "$label/latency.histogram.bin"
        $raw = [IO.File]::ReadAllBytes($path)
        if ($raw.Length -ne 4*$bins.Length) { throw "Invalid latency bins: $label" }
        $local = [int[]]::new($bins.Length)
        [Buffer]::BlockCopy($raw,0,$local,0,$raw.Length)
        $total = 0L
        for ($i=0; $i -lt $bins.Length; $i++) {
            if ($local[$i] -lt 0 -or ($i -eq 0 -and $local[$i] -ne 0)) { throw "Invalid latency count: $label" }
            $bins[$i] += $local[$i]
            $total += $local[$i]
        }
        if ($total -ne $data.Cells[$label].N) { throw "Latency count does not reconcile: $label" }
    }
    $ranks = @([long][Math]::Ceiling(0.99*$N), [long][Math]::Ceiling(0.999*$N))
    $result = [ordered]@{}
    $names = 'P99','P999'
    $seen=0L; $rank=0
    for ($i=1; $i -lt $bins.Length -and $rank -lt $ranks.Length; $i++) {
        $seen += $bins[$i]
        while ($rank -lt $ranks.Length -and $seen -ge $ranks[$rank]) {
            $shift = [Math]::Max(0,($i -shr 8)-1)
            $low = ([long]($i-($shift -shl 8))) -shl $shift
            $result[$names[$rank]] = @{Low=$low;High=($low+((1L -shl $shift)-1))}
            $rank++
        }
    }
    if ($rank -ne $ranks.Length) { throw 'Histogram could not represent required ranks' }
    return $result
}

function Measure-C07Comparison($a,$b,[switch]$Control){
    $enough=$a.ClientSec -ge $plan.MinCpuEachPeerSeconds -and $b.ClientSec -ge $plan.MinCpuEachPeerSeconds -and
        $a.ServerSec -ge $plan.MinCpuEachPeerSeconds -and $b.ServerSec -ge $plan.MinCpuEachPeerSeconds -and
        $a.ClientSec+$a.ServerSec -ge $plan.MinCpuCombinedSeconds -and $b.ClientSec+$b.ServerSec -ge $plan.MinCpuCombinedSeconds
    $r=[ordered]@{ClientCpuRatio=$b.ClientCPU/$a.ClientCPU; ServerCpuRatio=$b.ServerCPU/$a.ServerCPU
        ClientCycleRatio=$b.ClientCycles/$a.ClientCycles; ServerCycleRatio=$b.ServerCycles/$a.ServerCycles
        QpsRatio=$b.QPS/$a.QPS; ClientBytesSaved=$a.ClientB-$b.ClientB; ServerBytesSaved=$a.ServerB-$b.ServerB
        P99Upper=$b.Tail.P99.High/[double]$a.Tail.P99.Low; P999Upper=$b.Tail.P999.High/[double]$a.Tail.P999.Low
        ValidPace=$a.ValidPace -and $b.ValidPace; EnoughCPU=$enough}
    $cpu=($r.ClientCpuRatio -le 1+$plan.CpuTolerance -and $r.ServerCpuRatio -le 1+$plan.CpuTolerance)
    $tail=($r.P99Upper -le 1+$plan.TailTolerance -and $r.P999Upper -le 1+$plan.TailTolerance)
    if($Control){
        $cpu=$cpu -and $r.ClientCpuRatio -ge 1-$plan.CpuTolerance -and $r.ServerCpuRatio -ge 1-$plan.CpuTolerance
        $tail=$tail -and ($a.Tail.P99.High/[double]$b.Tail.P99.Low) -le 1+$plan.TailTolerance -and
            ($a.Tail.P999.High/[double]$b.Tail.P999.Low) -le 1+$plan.TailTolerance
    }
    $r.WithinBudget=$cpu -and $tail -and [Math]::Abs($r.QpsRatio-1) -le $plan.RateTolerance
    $r
}

$board=$null
try{
    Save
    if ((git diff --name-only $refs.A0 $refs.B0 -- src/SharpLink.Server src/SharpLink.Runtime src/SharpLink.Abstractions src/SharpLink.Sdk)) {
        throw 'The compared product refs are not a client-only difference.'
    }
    foreach($role in $trees.Keys){
        $tree=$trees[$role]
        [void][IO.Directory]::CreateDirectory($tree)
        $archive=Join-Path $buildRoot "$role.tar"
        git archive --format=tar ("--output="+$archive) $refs[$role]
        if($LASTEXITCODE -ne 0){throw "Could not export exact $role"}
        tar.exe -xf $archive -C $tree
        if($LASTEXITCODE -ne 0){throw "Could not unpack $role"}
        Copy-Item -LiteralPath (Join-Path $root $fixture) -Destination (Join-Path $tree 'test') -Recurse
        Push-Location -LiteralPath $tree
        try{
            dotnet build "$fixture/SharpLink.LocalAllocation.csproj" -c Release -m:3 --disable-build-servers --nologo 2>&1 |
                Tee-Object -FilePath (Join-Path $out "build-$role.log")|Out-Host
            if($LASTEXITCODE -ne 0){throw "Could not compile $role"}
        }finally{Pop-Location}
    }
    Add-Type -Path (Join-Path $PSScriptRoot 'WindowsPerfNative.cs')
    [uint64]$available=[Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64()
    $data.GuestTopology=[WindowsPerfNative]::Topology()
    $cores=@(foreach($rec in $data.GuestTopology){
        if($rec.Type -eq 'Core' -and $rec.Group -eq 0 -and ($rec.Mask -band $available) -ne 0){[uint64]$rec.Mask}
    })
    if($FunctionalOnly){
        [uint64]$clientMask=$available
        [uint64]$serverMask=$available
        $basis='Local functional only; no formal placement or CPU measurement.'
    } elseif($cores.Count -ge 4){
        $one=@(foreach($core in $cores){
            foreach($i in 0..63){
                [uint64]$candidateBit=[uint64]1 -shl $i
                if(($candidateBit -band $core -band $available) -ne 0){$candidateBit;break}
            }
        })
        [uint64]$clientMask=$one[0] -bor $one[1]
        [uint64]$serverMask=$one[2] -bor $one[3]
        $basis='Two guest cores per peer, one logical thread per core.'
    } else {
        $full=@($cores | ForEach-Object {[uint64]($_ -band $available)} |
            Where-Object {[System.Numerics.BitOperations]::PopCount([uint64]$_) -eq 2})
        if($full.Count -lt 2){$data.Status='NO_DISJOINT_GUEST_CORES';return}
        [uint64]$clientMask=$full[0]
        [uint64]$serverMask=$full[1]
        $basis='Separate guest cores, each with both siblings. Not the local CCD experiment.'
    }
    if(!$FunctionalOnly -and ($clientMask -band $serverMask) -ne 0){throw 'Placement overlaps'}
    $clientCpuCount=[System.Numerics.BitOperations]::PopCount($clientMask)
    $serverCpuCount=[System.Numerics.BitOperations]::PopCount($serverMask)
    $data.Placement=@{ClientMask=$clientMask;ServerMask=$serverMask;Basis=$basis}
    $env:DOTNET_TieredCompilation='0'
    $verify=@('A0','B0','B0','A0')
    $board=Open-RetryBoard $trees.A0 $trees (Join-Path $out 'verify-board') $serverMask $mode 4 16000 1 $verify -Verify -ClientMask $clientMask
    $data.Functional=@()
    for($i=0;$i -lt $verify.Count;$i++){
        $role=$verify[$i]
        $f=Invoke-RetryBoardTurn $board $role
        $data.Functional+=Read-Window "verify-$i" $role $f verify 4 16000 $null
    }
    Join-RetryBoard $board
    Close-RetryBoard $board
    $board=$null
    if(@($data.Functional.ServerPid|Select-Object -Unique).Count -ne 1 -or
       @($data.Functional.Session|Select-Object -Unique).Count -ne 2){throw 'The immediate control did not use one warm listener and separate sessions.'}
    Save
    if($FunctionalOnly){$data.Status='FUNCTIONAL_PASS';return}

    $groups=0
    $period=0
    foreach($p in $plan.CalibrationPeriodsUs){
        $cal=@{A0=$trees.A0;B0=$trees.A0}
        $order=@('A0','B0','A0','B0')
        $board=Open-RetryBoard $trees.A0 $cal (Join-Path $out "cal-board-$p") $serverMask $mode $plan.CalibrationGroups $p 1 $order -ClientMask $clientMask
        foreach($role in 'A0','B0'){[void](Invoke-RetryBoardTurn $board $role)}
        $a=Read-Window "cal-$p-1" A0 (Invoke-RetryBoardTurn $board A0) measured $plan.CalibrationGroups $p $null
        $b=Read-Window "cal-$p-2" A0 (Invoke-RetryBoardTurn $board B0) measured $plan.CalibrationGroups $p $null
        Join-RetryBoard $board
        Close-RetryBoard $board
        $board=$null
        $required=0.0
        foreach($row in @($a,$b)){
            foreach($ratio in @((6.5/$row.ClientSec),(6.5/$row.ServerSec),(16.5/($row.ClientSec+$row.ServerSec)))){
                $required=[Math]::Max($required,$ratio)
            }
        }
        $g=[int][Math]::Ceiling($required*$plan.CalibrationGroups)
        $eligible=$a.ValidPace -and $b.ValidPace -and $g -le 5120 -and $g*$p -le $plan.MaxWindowSeconds*1e6
        $data.Calibrations+=@{PeriodUs=$p;SelectedGroups=$g;Eligible=$eligible;Pace=@($a.ValidPace,$b.ValidPace)}
        Save
        if($eligible){$period=$p;$groups=$g;break}
    }
    if(!$groups){$data.Status='INCONCLUSIVE_STOCK_CALIBRATION';return}
    $data.FrozenPeriodUs=$period;$data.FrozenGroups=$groups
    $order=@('A0','B0')+@($turns.Values)
    $board=Open-RetryBoard $trees.A0 $trees (Join-Path $out 'pair-board') $serverMask $mode $groups $period 4 $order -ClientMask $clientMask
    $data.Warm=[ordered]@{}
    foreach($role in 'A0','B0'){
        $data.Warm[$role]=Read-Window "warm-$role" $role (Invoke-RetryBoardTurn $board $role) warmup 128 $period $null
    }
    if($data.Warm.A0.ServerPid -ne $data.Warm.B0.ServerPid -or $data.Warm.A0.Listener -ne $data.Warm.B0.Listener -or
       $data.Warm.A0.ClientPid -eq $data.Warm.B0.ClientPid -or $data.Warm.A0.Session -eq $data.Warm.B0.Session -or
       (ConvertTo-Json $data.Warm.A0.Profile -Compress) -cne (ConvertTo-Json $data.Warm.B0.Profile -Compress)){
        throw 'Expected one exact stock listener and two original client sessions.'
    }
    foreach($label in $turns.Keys){
        $role=$turns[$label]
        $f=Invoke-RetryBoardTurn $board $role
        [void](Read-Window $label $role $f measured $groups $period $data.Warm[$role])
        if($label -eq 'A2'){
            $aa=Measure-C07Comparison $data.Cells.A1 $data.Cells.A2 -Control
            $data.Controls=[ordered]@{AA=$aa}
            Save
            if(!$aa.ValidPace){
                $data.Status='INCONCLUSIVE_STOCK_PACE';return
            }
            if(!$aa.EnoughCPU -or !$aa.WithinBudget){
                $data.Status='INCONCLUSIVE_STOCK_AA_BUDGET';return
            }
        }
        Start-Sleep -Milliseconds 150
    }
    Join-RetryBoard $board
    $data.Controls.BB=Measure-C07Comparison $data.Cells.B3 $data.Cells.B4 -Control
    $data.Directions=@{AB=(Measure-C07Comparison $data.Cells.A3 $data.Cells.B1);BA=(Measure-C07Comparison $data.Cells.A4 $data.Cells.B2)}
    $data.Status=if($data.Directions.Values|Where-Object { !$_.ValidPace -or !$_.EnoughCPU }){
        'INCONCLUSIVE_DIRECTIONAL_PACE_OR_CPU'
    } elseif($data.Directions.Values|Where-Object { !$_.WithinBudget }){
        'OUTSIDE_IMMEDIATE_CONTROL_BUDGET'
    } else {
        'PASS_IMMEDIATE_CONTROL'
    }
}catch{
    $data.Status='ERROR';$data.Error=$_.ToString();throw
}finally{
    try{Close-RetryBoard $board}finally{Save;Write-Host "$Pair immediate control: $($data.Status)"}
}
