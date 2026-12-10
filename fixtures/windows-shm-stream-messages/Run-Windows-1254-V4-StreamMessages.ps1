[CmdletBinding(DefaultParameterSetName='check')]
param(
    [Parameter(ParameterSetName='check')][switch]$CheckOnly,
    [Parameter(Mandatory,ParameterSetName='verify')][switch]$Verify,
    [Parameter(Mandatory,ParameterSetName='formal')][switch]$RunFormal,
    [Parameter(Mandatory,ParameterSetName='formal')][DateTimeOffset]$LatestStart,
    [Parameter(Mandatory,ParameterSetName='formal')][string]$Handoff,
    [Parameter(Mandatory,ParameterSetName='formal')]
    [Parameter(ParameterSetName='check')]
    [Parameter(ParameterSetName='verify')]
    [uint64]$ServerMask=0x1228,
    [Parameter(Mandatory,ParameterSetName='formal')]
    [Parameter(ParameterSetName='check')]
    [Parameter(ParameterSetName='verify')]
    [uint64]$ClientMask=0x12410000,
    [Parameter(Mandatory,ParameterSetName='formal')]
    [Parameter(Mandatory,ParameterSetName='verify')]
    [ValidatePattern('^[a-z0-9][a-z0-9-]{0,47}$')][string]$Batch
)
$ErrorActionPreference='Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -eq 'true') { throw 'Use the local Windows lane.' }
$owner='typed-interceptor-1254-global-shm'
$source=Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'SOURCE-IDENTITY.json') | ConvertFrom-Json -AsHashtable
$head=$source.Candidate
$base=$source.Dev
$baseTree=$source.DevTree
$ScheduleId='1254-v4-exact-stream64-msg-toggle-long-8-v1'
$AdmissionPolicyId='1254-v4-exact-full32-native-5s-triplets-v1'
$sequence=@('D0','A0','B0','D1','D2','B1','A1','D3')
$profile='EXACT_SHM_SERVER_STREAM_64_ITEMS_CLOSED_C8'
$coord=Join-Path $env:LOCALAPPDATA 'SharpLinkPerf\20261207'
$queue=Join-Path $coord 'queue.md'
$tree=$source.CandidateTree
$exe=(Get-Command dotnet.exe -CommandType Application).Source
$targets=@{}
foreach ($name in 'dev','candidate') {
    $dll=Join-Path $PSScriptRoot "$name/bin/Release/net10.0/SharpLink.Benchmarks.dll"
    $identity=Get-Content -LiteralPath (Join-Path $PSScriptRoot "$name/product-identity.json") -Raw|ConvertFrom-Json -AsHashtable
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)){throw "Missing exact product fixture: $dll"}
    $targets[$name]=@{Dll=$dll; Modules=$identity}
}
if ($targets.dev.Modules['System.Text.Json'] -cne $targets.candidate.Modules['System.Text.Json']) {
    throw 'Baseline and candidate use different System.Text.Json assemblies'
}

function Get-Owner {
    $m=[regex]::Matches((Get-Content -LiteralPath $queue -Raw),'(?m)^<!-- active-owner: ([a-z0-9-]+) -->[ \t]*\r?$')
    if($m.Count -eq 0){throw 'No current Windows queue entry'}
    $m[$m.Count-1].Groups[1].Value
}
function Assert-Owner {
    $body=Get-Content -LiteralPath $queue -Raw
    $owners=[regex]::Matches($body,'(?m)^<!-- active-owner: ([a-z0-9-]+) -->[ \t]*\r?$')
    $slots=[regex]::Matches($body,'(?m)^<!-- slot: ([a-z0-9-]+) -->[ \t]*\r?$')
    if(!$owners.Count -or $owners[$owners.Count-1].Groups[1].Value -ne $owner -or
       !$slots.Count -or $slots[$slots.Count-1].Groups[1].Value -ne $Batch) {
        throw "Requires explicit Windows queue assignment to $owner / $Batch"
    }
}
function Assert-Start {
    Assert-Owner
    $now=[DateTimeOffset]::Now
    if($now -ge $LatestStart){throw 'The explicitly authorized start time expired'}
    $ticket=Get-Content -LiteralPath $Handoff -Raw|ConvertFrom-Json -AsHashtable -DateKind String
    $issued=[DateTimeOffset]::Parse($ticket.IssuedAt)
    $coordLock=Join-Path $coord 'exclusive-benchmark.lock'
    if($ticket.Slot -cne $Batch -or $ticket.RequiredOwner -cne $owner -or $ticket.FrozenTree -cne $tree -or
       $ticket.PublicHead -cne $head -or $ticket.BaselineHead -cne $base -or $ticket.BaselineTree -cne $baseTree -or
       $ticket.SystemTextJson -cne $source.SystemTextJson -or $ticket.Sdk -cne $source.Sdk -or $ticket.Profile -cne $profile -or $ticket.Concurrency -ne 8 -or
       $ticket.ScheduleId -cne $ScheduleId -or $ticket.AdmissionPolicyId -cne $AdmissionPolicyId -or
       ($ticket.Sequence -join ',') -cne ($sequence -join ',') -or $ticket.NativeWindowMs -ne 5000 -or
       $ticket.RequireFullNativeLP -ne $true -or $ticket.ListenerPid -ne $PID -or $issued -gt $now -or
       [DateTimeOffset]::Parse($ticket.LatestStart) -ne $LatestStart -or
       $ticket.FixedAffinity.ServerMask -ne $ServerMask -or $ticket.FixedAffinity.ClientMask -ne $ClientMask -or
       $ticket.Started -ne $false -or $ticket.State -cne 'ASSIGNED_PENDING_RUNNER_NATIVE_ADMISSION' -or
       [IO.Path]::GetFullPath($ticket.CanonicalLock) -ne $coordLock -or
       [IO.Path]::GetFullPath($ticket.FixtureLauncher) -ne $PSCommandPath -or
       [IO.Path]::GetFullPath($ticket.ResultDirectory) -ne $output) {
        throw 'The current coordinator ticket does not authorize this exact batch, expiry, masks and fixture'
    }
    $proof=Get-Content -Raw -LiteralPath $ticket.Proof | ConvertFrom-Json -AsHashtable -DateKind String
    $sampleEnd=[DateTimeOffset]::Parse($proof.Ended)
    if(!$proof.Qualified -or !$proof.FullAll32 -or $proof.Policy -cne $AdmissionPolicyId -or
       $proof.Fixed.ServerMask -ne $ServerMask -or $proof.Fixed.ClientMask -ne $ClientMask -or
       $proof.Decision.Decision -cne 'Pass' -or $proof.Windows.Count -ne 3 -or @($proof.Peers).Count -or
       @($proof.Windows | Where-Object {$_.ElapsedMs -lt 5000 -or $_.Count -ne 32 -or $_.Host -gt 10}).Count -or
       $sampleEnd -gt $issued -or ($issued-$sampleEnd).TotalSeconds -gt 120){
        throw 'The coordinator has not supplied a fresh matching full-32 native preflight'
    }
    $script:admissionTicket=$ticket
}
function Save($dir,$name,$data) {
    ConvertTo-Json -InputObject $data -Depth 20 | Set-Content -LiteralPath (Join-Path $dir "$name.json") -Encoding utf8
}
foreach($native in 'WindowsPerfNative.cs','LocalProcessCommand.cs','NativeReadinessEvidence.cs'){
    Add-Type -Path (Join-Path $PSScriptRoot $native)
}
. (Join-Path $PSScriptRoot 'Convert-QuietNativeSelectionWindow.ps1')
$topology=@([WindowsPerfNative]::Topology())
$hostCpu=(Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString).ProcessorNameString.Trim()
$l3=@($topology | Where-Object {$_.Type -eq 'Cache' -and $_.Level -eq 3} | Sort-Object Mask)
$cores=@($topology | Where-Object Type -eq 'Core' | Sort-Object Mask)
if($hostCpu -notmatch '7950X\b' -or $l3.Count -ne 2 -or $cores.Count -ne 16 -or
   ($l3[0].Mask -band $l3[1].Mask) -ne 0 -or @($topology | Where-Object Group -ne 0).Count){
    throw 'Windows did not expose the intended two physical 7950X CCDs.'
}
function Physical-Cores([uint64]$Mask){
    $members=@($cores | Where-Object {($_.Mask -band $Mask) -eq $_.Mask})
    if($members.Count -ne 8){throw 'Expected eight physical cores per CCD.'}
    foreach($core in $members){
        $threads=@(0..31 | Where-Object {$core.Mask -band ([uint64]1 -shl $_)})
        if($threads.Count -ne 2){throw 'Cannot confirm the SMT siblings.'}
        @{PhysicalMask=[uint64]$core.Mask; Threads=$threads}
    }
}
$physical=@{server=@(Physical-Cores $l3[0].Mask); client=@(Physical-Cores $l3[1].Mask)}
$cpuIds=@($physical.server + $physical.client | ForEach-Object {$_.Threads} | Sort-Object -Unique)
if($cpuIds.Count -ne 32){throw 'Unexpected native processor set.'}
function Other-Peers {
    Get-Process | Where-Object ProcessName -Match '^(SharpLink\.(Benchmarks|LoadTest[^.]*)|BenchmarkDotNet.*|dotnet-trace|iperf3|wrk|h2load|bombardier)$' |
        Select-Object ProcessName,Id
    foreach($proc in (Get-Process -Name dotnet,python,python3 -ErrorAction SilentlyContinue)){
        $cmd=[LocalProcessCommand]::Read($proc.Id)
        if($cmd -match '(?i)(SharpLink\.(Benchmarks|LoadTest[^.]*)\.dll(?:\s|"|$)|--rpc-allocation-baseline|run_(paired|matrix|duration|long)\.py)' -and
           $cmd -notmatch '(?i)(dotnet(?:\.exe)?"?\s+(?:build|test|restore)(?:\s|$)|MSBuild\.dll|VBCSCompiler\.dll)'){
            @{ProcessName=$proc.ProcessName;Id=$proc.Id}
        }
    }
}
. (Join-Path $PSScriptRoot 'FixedTopologyAdmission.ps1')

function Capture-NativeTriplet([string]$tag){
    $activityFile=Join-Path $output "$tag-activity.json"
    $decisionFile=Join-Path $output "$tag-admission.json"
    $started=[DateTimeOffset]::Now.ToString('o')
    $other=@(Other-Peers)
    if($other.Count){
        Write-Native $decisionFile @{Decision='OtherPeers';Before=$other;At=$started;Policy=$AdmissionPolicyId}
        throw 'Another performance process exists; leave it running.'
    }

    try{
        # Same-window native per-LP and GetSystemTimes, three consecutive windows.
        $raw=@([DirectCpuCounterProbe]::ReadNativeOnly(32,5000,3))
    } catch {
        Write-Native $decisionFile @{Decision='NativeReadError';At=$started;Error=$_.Exception.Message;Policy=$AdmissionPolicyId}
        throw
    }
    $samples=@(foreach($window in $raw){
        Convert-QuietNativeSelectionWindow -Window $window -ProcessorIds ([int[]]$cpuIds)
    })
    $ended=[DateTimeOffset]::Now.ToString('o')
    $other=@(Other-Peers)
    Write-Native $activityFile $samples
    $decision=Test-FixedNativeTriplet $roles $samples
    $decision.AllNativeLP=$true
    for($i=0;$i -lt $samples.Count;$i++){
        if($samples[$i].ElapsedMs -lt 5000){
            $decision.AllNativeLP=$false
            if($decision.Decision -ne 'RejectedLoad'){$decision.Decision='InvalidNativeTriplet'}
        }
        if($samples[$i].MissingLogical.Count -gt 0){$decision.AllNativeLP=$false}
    }
    if($decision.Decision -eq 'Pass' -and !$decision.AllNativeLP){$decision.Decision='MissingSelectedLogical'}
    $decision.At=$started; $decision.Ended=$ended
    $decision.Policy=$AdmissionPolicyId
    $decision.Affinity=@{ServerMask=$roles.server.Mask;ClientMask=$roles.client.Mask}
    if($other.Count){$decision.NativeDecision=$decision.Decision;$decision.Decision='OtherPeers';$decision.Peers=$other}
    Write-Native $decisionFile $decision
    $decision
}


function Write-Native($path,$value) {
    [IO.File]::WriteAllText($path,(ConvertTo-Json -InputObject $value -Depth 18)+[char]10)
}
$roles=Resolve-FixedRoles @{ServerMask=$ServerMask;ClientMask=$ClientMask} $physical
$hostRecord=[ordered]@{Head=$head;Tree=$tree;Processor=$hostCpu;GroupTopology=$topology;
    LogicalProcessorIds=$cpuIds;Selection=$roles;PowerScheme=(powercfg /getactivescheme|Out-String).Trim();
    ActualQueueOwner=(Get-Owner);RequiredOwner=$owner;Sources=$source;Products=$targets;Runtime='.NET 10.0.15'}
if(!$RunFormal -and !$Verify) {
    $hostRecord.OtherObservedProcesses=@(Other-Peers)
    $hostRecord.AcquiredLock=$false
    [pscustomobject]$hostRecord
    return
}
$output=Join-Path (Join-Path $PSScriptRoot 'receipts') $Batch
if ($RunFormal){Assert-Start}
if($Verify -and ((Get-Owner) -ne 'idle' -or @(Other-Peers).Count)){
    throw 'The ordinary fixed-work smoke is deferred while another performance owner or peer is active.'
}
if(Test-Path -LiteralPath $output){throw "Refuse to replace existing receipt: $output"}
[void](New-Item -ItemType Directory -Path $output)
Save $output 'host' $hostRecord

function VerifyPeer($meta,$role,$pidOfPeer,$affinity,$formal,$product) {
    $dll=$product.Dll
    $identity=$product.Modules
    if($meta.Role -ne $role -or $meta.Pid -ne $pidOfPeer -or $meta.Mask -ne $affinity -or
       $meta.Transport -ne 'Windows SHM' -or $meta.Runtime -ne '.NET 10.0.15' -or
       $meta.Width -ne 8 -or $meta.StreamItems -ne 64 -or $meta.ProcessorCount -ne 4 -or $meta.Formal -ne $formal -or
       $meta.SystemTextJson.Split('+')[0] -cne $source.SystemTextJson -or
       $meta.Compression -or $meta.ClientCallsObserved -or $meta.ServerCallsObserved) {
        throw "Invalid live $role mask, runtime, mode or session options"
    }
    if(@($meta.Product).Count -ne $identity.Count -or @($meta.Product.Name|Sort-Object -Unique).Count -ne $identity.Count){
        throw "Incomplete live $role module inventory"
    }
    foreach ($module in $meta.Product) {
        $file=Join-Path (Split-Path -LiteralPath $dll) ($module.Name + '.dll')
        if ($module.Location -ne $file -or $identity[$module.Name] -ne $module.Mvid){
            throw "Live module mismatch: $role / $($module.Name)"
        }
    }
}

function Invoke-Arm([int]$index,[string]$label,[bool]$formal) {
    $name=if($label.StartsWith('D')){'dev'}else{'candidate'}
    $product=$targets[$name]
    $dll=$product.Dll
    $depth=if($label.StartsWith('B')){1}else{0}
    if($formal){Assert-Owner; if(!$lease){throw 'Owning coordinator has no live exclusive handle'}}
    $kind=if($formal){'formal'}else{'verify'}
    $path=Join-Path $output ('{0:00}-{1}-depth-{2}' -f $index,$label,$depth)
    [void](New-Item -ItemType Directory -Path $path)
    $shm='sl-depth-'+[guid]::NewGuid().ToString('N')
    $s=$null;$c=$null
    try {
        $s=[WindowsPerfNative]::Launch($exe, @('--fx-version','10.0.15',$dll,'server',$shm,$path,$kind,
            [string]$depth,[string]$serverMask),$path,$serverMask)
        $limit=[Diagnostics.Stopwatch]::StartNew()
        while(!(Test-Path -LiteralPath (Join-Path $path 'server-listening'))){
            if($s.HasExited -or $limit.Elapsed.TotalSeconds -ge 23){throw "Server did not start: $path"}
            Start-Sleep -Milliseconds 25
        }
        $c=[WindowsPerfNative]::Launch($exe, @('--fx-version','10.0.15',$dll,'client',$shm,$path,$kind,
            [string]$depth,[string]$clientMask),$path,$clientMask)
        if(!$c.WaitForExit(125000) -or $c.ExitCode -ne 0 -or !$s.WaitForExit(13000) -or $s.ExitCode -ne 0){
            throw "One owned role failed or missed its deadline: $path"
        }
        Save $path 'processes' @{Client=$c.Pid;Server=$s.Pid;ClientExit=$c.ExitCode;ServerExit=$s.ExitCode}
    } finally {
        try { if($c){$c.Dispose()} }
        finally { if($s){$s.Dispose()} }
    }
    $cMeta=Get-Content -LiteralPath (Join-Path $path 'client.json') -Raw|ConvertFrom-Json
    $sMeta=Get-Content -LiteralPath (Join-Path $path 'server.json') -Raw|ConvertFrom-Json
    VerifyPeer $cMeta 'client' $c.Pid $clientMask $formal $product
    VerifyPeer $sMeta 'server' $s.Pid $serverMask $formal $product
    if($cMeta.QpcFrequency -ne $sMeta.QpcFrequency -or $cMeta.QpcFrequency -ne [Diagnostics.Stopwatch]::Frequency -or
       ($cMeta.Product|ConvertTo-Json -Compress) -ne ($sMeta.Product|ConvertTo-Json -Compress)){throw 'Peer clock or binaries diverged'}
    $client=Get-Content -LiteralPath (Join-Path $path 'arm-client.json') -Raw|ConvertFrom-Json
    $server=Get-Content -LiteralPath (Join-Path $path 'arm-server.json') -Raw|ConvertFrom-Json
    $sClose=Get-Content -LiteralPath (Join-Path $path 'server-close.json') -Raw|ConvertFrom-Json
    $cClose=Get-Content -LiteralPath (Join-Path $path 'client-close.json') -Raw|ConvertFrom-Json
    $sessions=@(@($client,$server,$cMeta,$sMeta,$sClose,$cClose)|ForEach-Object PhysicalSession|Select-Object -Unique)
    if($sessions.Count -ne 1 -or [guid]$sessions[0] -eq [Guid]::Empty -or
       !$cClose.Final.Empty -or !$sClose.SessionEnded -or !$sClose.CleanupCompleted -or $sClose.Owned -ne 0) {
        throw 'The prepared Session did not physically drain and close'
    }
    $proofDepth=if($formal){0}else{$depth}
    foreach($x in $client,$server){
        if($x.Depth -ne $depth -or @($x.ProofHits).Count -ne $proofDepth -or @($x.ProofHits|Where-Object {$_ -ne 512}).Count){
            throw 'Missing actual per-stage proof'
        }
    }
    $expectedNames=if($formal){'warm,cpu-1,cpu-2,warm-tail,tail-1,tail-2'}else{'smoke,smoke-tail'}
    $duration=if($formal){@(18000,15000,15000,2000,20000,20000)}else{@(0,0)}
    if(($client.Windows.Kind -join ',') -ne $expectedNames -or ($server.Windows.Kind -join ',') -ne $expectedNames){
        throw 'fixed window order changed'
    }
    $freq=[double]$cMeta.QpcFrequency
    $cutReceipts=@()
    for($i=0;$i -lt $duration.Count;$i++){
        $a=$client.Windows[$i];$b=$server.Windows[$i]
        $success=[long]$a.WorkerCompleted
        if($a.DurationMs -ne $duration[$i] -or $b.DurationMs -ne $duration[$i] -or $success -le 0 -or
           $a.MinPerWorker -le 0 -or $null -ne $b.WorkerCompleted -or
           !$a.Initial.Empty -or !$a.Final.Empty -or !$b.Initial.Empty -or !$b.Final.Empty){
            throw 'incomplete work or missing physical boundary'
        }
        if($duration[$i] -gt 0){
            if(($a.RunCutQpc-$a.RunStartQpc) -ne [long]($freq*$duration[$i]/1000) -or
               $a.RunEndQpc -lt $a.RunCutQpc -or ($success % 4) -ne 0){
                throw 'prescribed QPC deadline or complete work block not observed'
            }
            $cutReceipts+=[pscustomobject]@{Name=$a.Kind;Completed=$success;MinPerWorker=$a.MinPerWorker;
                CutTailMs=(($a.RunEndQpc-$a.RunCutQpc)*1000.0/$freq)}
        } elseif($success -ne 64){
            throw 'missing functional replies'
        }
        if(!$formal -and ($a.StartCpu.Value100ns -ne 0 -or $a.EndCpu.Value100ns -ne 0 -or
           $b.StartCpu.Value100ns -ne 0 -or $b.EndCpu.Value100ns -ne 0 -or
           $a.BeforeBytes -ne 0 -or $b.BeforeBytes -ne 0 -or $null -ne $a.Tail -or $null -ne $b.Tail)){
            throw 'short proof unexpectedly collected score data'
        }
    }
    if(!$formal){
        if($null -ne $client.Tail -or $null -ne $server.Tail -or
            @(Get-ChildItem -LiteralPath $path -Filter '*histogram*').Count){throw 'short proof unexpectedly persisted a tail sample'}
        return [pscustomobject]@{Label=$label;Product=$name;Depth=$depth;Session=$sessions[0];CallsPerWindow=64;Windows=2;ClientProofHits=@($client.ProofHits);ServerProofHits=@($server.ProofHits);
            Client=$c.Pid;Server=$s.Pid;HistogramExerciseOnly=$true;Measured=$false}
    }

    $cpuWindows=@(for($i=1;$i -le 2;$i++){
        $x=$client.Windows[$i];$y=$server.Windows[$i]
        $cut=$cutReceipts[$i]
        $n=[long]$x.WorkerCompleted
        $ct=[long]$x.EndCpu.Value100ns-[long]$x.StartCpu.Value100ns
        $st=[long]$y.EndCpu.Value100ns-[long]$y.StartCpu.Value100ns
        $edges=@($x.StartCpu,$x.EndCpu,$y.StartCpu,$y.EndCpu)
        $widestEdge=($edges|ForEach-Object{($_.AfterQpc-$_.BeforeQpc)*1000.0/$freq}|Measure-Object -Maximum).Maximum
        $covers=($x.StartCpu.AfterQpc -le $x.RunStartQpc -and $y.StartCpu.AfterQpc -le $x.RunStartQpc -and
                 $x.EndCpu.BeforeQpc -ge $x.RunEndQpc -and $y.EndCpu.BeforeQpc -ge $x.RunEndQpc)
        $maxOutsideEdgeMs=1000.0/$freq*([double](@(
            ($x.RunStartQpc-$x.StartCpu.AfterQpc),($x.RunStartQpc-$y.StartCpu.AfterQpc),
            ($x.EndCpu.BeforeQpc-$x.RunEndQpc),($y.EndCpu.BeforeQpc-$x.RunEndQpc))|Measure-Object -Maximum).Maximum)
        # Both process counters have an independently observable wall-time ceiling of four cores.
        $cCeiling=4.0*($x.EndCpu.AfterQpc-$x.StartCpu.BeforeQpc)*10000000/$freq+312500
        $sCeiling=4.0*($y.EndCpu.AfterQpc-$y.StartCpu.BeforeQpc)*10000000/$freq+312500
        if($ct -le 0 -or $st -le 0){throw 'missing process CPU counter'}
        [pscustomobject]@{
            Name=$x.Kind;Calls=$n;ElapsedQpc=$x.RunEndQpc-$x.RunStartQpc;CutTailMs=$cut.CutTailMs
            ClientCpu100ns=$ct;ServerCpu100ns=$st;CounterEdgeMaxMs=$widestEdge;CounterOuterGapMaxMs=$maxOutsideEdgeMs;CounterCoversWork=$covers
            CounterPrecisionOk=($ct -ge 80000000 -and $st -ge 80000000 -and $covers -and $widestEdge -le 50 -and $maxOutsideEdgeMs -le 50 -and
                $ct -le $cCeiling -and $st -le $sCeiling)
            ClientTwoQuantumPct=31250000.0/$ct;ServerTwoQuantumPct=31250000.0/$st
            Qps=$n*$freq/($x.RunEndQpc-$x.RunStartQpc)
            ClientCpuUs=$ct/(10.0*$n);ServerCpuUs=$st/(10.0*$n);TotalCpuUs=($ct+$st)/(10.0*$n)
        }
    })
    function Validated-Tail($t,[long]$count,[string]$label,[bool]$stopOk) {
        $file=Join-Path $path ($label+'-histogram-int32.bin')
        if($null -eq $t -or $t.HistogramFile -ne ($label+'-histogram-int32.bin') -or
           $t.BinCount -ne 14336 -or (Get-Item -LiteralPath $file).Length -ne (14336*4) -or
           $t.Frequency -ne $freq -or $t.Count -ne $count -or
           $t.P99.Low -le 0 -or $t.P99.Low -gt $t.P99.High -or
           $t.P999.Low -lt $t.P99.Low -or $t.P999.Low -gt $t.P999.High -or $t.P999.High -lt $t.P99.High){
            throw 'latency histogram shape or count is invalid'
        }
        if ($t.P50.Low -le 0 -or $t.P50.Low -gt $t.P50.High -or $t.P50.Low -gt $t.P90.Low -or
            $t.P50.High -gt $t.P90.High -or $t.P90.Low -gt $t.P90.High -or
            $t.P90.Low -gt $t.P99.Low -or $t.P90.High -gt $t.P99.High) {
            throw 'P50/P90 histogram ranks are invalid'
        }
        [pscustomobject]@{Name=$label;Calls=$count;Qualified=($count -ge 100000 -and $stopOk);
            P50LowerUs=$t.P50.Low*1e6/$freq;P50Us=$t.P50.High*1e6/$freq;
            P90LowerUs=$t.P90.Low*1e6/$freq;P90Us=$t.P90.High*1e6/$freq;
            P99LowerUs=$t.P99.Low*1e6/$freq;P99Us=$t.P99.High*1e6/$freq;
            P999LowerUs=$t.P999.Low*1e6/$freq;P999Us=$t.P999.High*1e6/$freq}
    }
    $tailWindows=@(for($i=4;$i -le 5;$i++){
        $x=$client.Windows[$i]
        $tailRow=Validated-Tail $x.Tail $x.WorkerCompleted $x.Kind ($cutReceipts[$i].CutTailMs -le 50)
        $tailRow | Add-Member -NotePropertyName Qps -NotePropertyValue ($x.WorkerCompleted*$freq/($x.RunEndQpc-$x.RunStartQpc))
        $tailRow
    })
    $n=($cpuWindows.Calls|Measure-Object -Sum).Sum
    $ct=($cpuWindows.ClientCpu100ns|Measure-Object -Sum).Sum
    $st=($cpuWindows.ServerCpu100ns|Measure-Object -Sum).Sum
    $tailN=($tailWindows.Calls|Measure-Object -Sum).Sum
    $aggregate=Validated-Tail $client.Tail $tailN 'tail-all' $true
    [pscustomobject]@{
        Label=$label;Product=$name;Depth=$depth;Session=$sessions[0];Client=$c.Pid;Server=$s.Pid;Calls=$n;TailCalls=$tailN;ItemsPerCall=64
        Qps=$n*$freq/($cpuWindows.ElapsedQpc|Measure-Object -Sum).Sum
        ClientCpuUs=$ct/(10.0*$n);ServerCpuUs=$st/(10.0*$n);TotalCpuUs=($ct+$st)/(10.0*$n)
        CpuQuality=(0 -eq @($cpuWindows|Where-Object{!$_.CounterPrecisionOk -or $_.CutTailMs -gt 50}).Count)
        TailQuality=(0 -eq @($tailWindows|Where-Object{!$_.Qualified}).Count)
        P50LowerUs=$aggregate.P50LowerUs;P50Us=$aggregate.P50Us
        P90LowerUs=$aggregate.P90LowerUs;P90Us=$aggregate.P90Us
        P99LowerUs=$aggregate.P99LowerUs;P99Us=$aggregate.P99Us
        P999LowerUs=$aggregate.P999LowerUs;P999Us=$aggregate.P999Us
        CpuWindows=$cpuWindows;TailWindows=$tailWindows;ObservedCuts=$cutReceipts
    }
}
function Symmetric([double]$a,[double]$b) { [math]::Max($a/$b, $b/$a) }
function Cpu-Ratios($a,$b,[bool]$symmetric) {
    $r=[ordered]@{}
    foreach($k in 'Qps','ClientCpuUs','ServerCpuUs','TotalCpuUs'){
        $r[$k]=if($symmetric){Symmetric $a.$k $b.$k}else{$b.$k/$a.$k}
    }
    $r
}
function Tail-Ratios($a,$b,[bool]$symmetric) {
    $r=[ordered]@{}
    foreach($k in 'P50','P90','P99','P999'){
        $upper=$k+'Us';$lower=$k+'LowerUs'
        $r[$upper]=if($symmetric){[math]::Max($a.$upper/$b.$lower,$b.$upper/$a.$lower)}else{$b.$upper/$a.$lower}
    }
    $r
}
function Within-Cpu($r,[bool]$same) {
    $q=if($same){$r.Qps -le 1/0.97}else{$r.Qps -ge 0.97}
    $q -and $r.ClientCpuUs -le 1.03 -and $r.ServerCpuUs -le 1.03 -and $r.TotalCpuUs -le 1.03
}
function Within-Tail($r) {$r.P99Us -le 1.10 -and $r.P999Us -le 1.10}
function Matched($a,$b,[bool]$same) {
    $cpu=Cpu-Ratios $a $b $same
    $tail=Tail-Ratios $a $b $same
    $cpuBy=@(for($i=0;$i -lt 2;$i++){Cpu-Ratios $a.CpuWindows[$i] $b.CpuWindows[$i] $same})
    $tailBy=@(for($i=0;$i -lt 2;$i++){Tail-Ratios $a.TailWindows[$i] $b.TailWindows[$i] $same})
    $cpuWithin=(Within-Cpu $cpu $same) -and (Within-Cpu $cpuBy[0] $same) -and (Within-Cpu $cpuBy[1] $same)
    $tailWithin=(Within-Tail $tail) -and (Within-Tail $tailBy[0]) -and (Within-Tail $tailBy[1])
    [ordered]@{OverallCpu=$cpu;OverallTail=$tail;CpuByWindow=$cpuBy;TailByWindow=$tailBy;
        OldSession=$a.Session;NewSession=$b.Session;Reference=$a.Label;Compared=$b.Label;
        CpuQuality=($a.CpuQuality -and $b.CpuQuality);TailQuality=($a.TailQuality -and $b.TailQuality);
        CpuWithin=$cpuWithin;TailWithin=$tailWithin;
        CpuQualified=($a.CpuQuality -and $b.CpuQuality -and $cpuWithin);
        TailQualified=($a.TailQuality -and $b.TailQuality -and $tailWithin)}
}
function Tune-Environment {
    $env:DOTNET_TieredCompilation='0'
    $env:DOTNET_ROLL_FORWARD='Disable'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    foreach($key in 'DOTNET_PROCESSOR_COUNT','COMPlus_ProcessorCount','COMPlus_TieredCompilation'){
        [Environment]::SetEnvironmentVariable($key,$null,'Process')
    }
}
$keys=@('DOTNET_TieredCompilation','DOTNET_ROLL_FORWARD','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_PROCESSOR_COUNT',
        'COMPlus_ProcessorCount','COMPlus_TieredCompilation','SHARPLINK_FORMAL_1254_OWNER')
$old=@{}
foreach($key in $keys){$old[$key]=[Environment]::GetEnvironmentVariable($key,'Process')}
$runs=[Collections.Generic.List[object]]::new()
$lease=$null;$heldAt=$null;$decision='INCOMPLETE';$err=$null;$comparisons=@()
$scoredStart=$null; $anchors=@(); $decisions=$null
try {
    Tune-Environment
    if($Verify){
        foreach($name in 'D','A','B'){$runs.Add((Invoke-Arm ($runs.Count+1) $name $false))}
        $decision='FUNCTIONAL_ONLY'
    } else {
        Assert-Start
        $beforeLock=Capture-NativeTriplet 'before-lock'
        if($beforeLock.Decision -ne 'Pass'){
            $decision=$beforeLock.Decision
            throw "Native entrance before lock failed: $decision"
        }
        Assert-Start
        while(!$lease){
            Assert-Start
            try {
                $lease=[IO.FileStream]::new((Join-Path $coord 'exclusive-benchmark.lock'),
                    [IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
            } catch [IO.IOException] {
                if(($_.Exception.HResult -band 65535) -notin 32,33){throw}
                Start-Sleep -Milliseconds 500
            }
        }
        $heldAt=[DateTimeOffset]::Now.ToString('o')
        Save $output 'admission-ticket' $script:admissionTicket
        $underLock=Capture-NativeTriplet 'owned-lock'
        if($underLock.Decision -ne 'Pass'){
            $decision=$underLock.Decision
            throw "Native entrance with lock held failed: $decision"
        }
        Assert-Start
        $env:SHARPLINK_FORMAL_1254_OWNER=$owner
        $scoredStart=[DateTimeOffset]::Now.ToString('o')
        Save $output 'started' @{At=$scoredStart;Slot=$Batch;LauncherPid=$PID;HeldAt=$heldAt;Owner=$owner}
        $byLabel=@{}
        for($i=0;$i -lt $sequence.Count;$i++){
            $label=$sequence[$i]
            $arm=Invoke-Arm ($i+1) $label $true
            $runs.Add($arm)
            $byLabel[$label]=$arm
            Save $output 'progress' $runs.ToArray()
        }
        if(@($byLabel.Values.Session|Sort-Object -Unique).Count -ne $sequence.Count){
            throw 'Sessions were not independent across measured arms'
        }
        $anchors=@(
            (Matched $byLabel.D0 $byLabel.D1 $true),
            (Matched $byLabel.D1 $byLabel.D2 $true),
            (Matched $byLabel.D2 $byLabel.D3 $true),
            (Matched $byLabel.A0 $byLabel.A1 $true)
        )
        Save $output 'anchors' $anchors
        Save $output 'drift' ([ordered]@{
            DevFirstToLast=(Matched $byLabel.D0 $byLabel.D3 $true)
            EnabledRepeat=(Matched $byLabel.B0 $byLabel.B1 $true)
        })
        $defs=@(
            @{Name='Default';Order='DA';Ref='D0';Test='A0'},
            @{Name='Default';Order='AD';Ref='D3';Test='A1'},
            @{Name='TypedToggle';Order='AB';Ref='A0';Test='B0'},
            @{Name='TypedToggle';Order='BA';Ref='A1';Test='B1'},
            @{Name='Total';Order='BD';Ref='D1';Test='B0'},
            @{Name='Total';Order='DB';Ref='D2';Test='B1'}
        )
        foreach($pair in $defs){
            $entry=Matched $byLabel[$pair.Ref] $byLabel[$pair.Test] $false
            $entry.Name=$pair.Name
            $entry.Order=$pair.Order
            $comparisons+=,[pscustomobject]$entry
        }
        $decisions=[ordered]@{}
        foreach($serie in 'Default','TypedToggle','Total'){
            $pairs=@($comparisons|Where-Object Name -eq $serie)
            $relevant=if($serie -eq 'TypedToggle'){@($anchors[3])}elseif($serie -eq 'Total'){@($anchors[0..2])}else{$anchors}
            $decisionFor=[ordered]@{}
            foreach($metric in 'Cpu','Tail'){
                $q=$metric+'Qualified';$qual=$metric+'Quality'
                $decisionFor[$metric]=if(@($relevant|Where-Object{!($_[$q])}).Count){'INCONCLUSIVE_STOCK_DRIFT_OR_QUALITY'}
                    elseif(@($pairs|Where-Object{!($_.$qual)}).Count){'INCONCLUSIVE_WINDOW_QUALITY'}
                    elseif(@($pairs|Where-Object{!($_.$q)}).Count){'OUTSIDE_MARGIN'}
                    else{'WITHIN_MARGIN'}
            }
            $decisions[$serie]=$decisionFor
        }
        Save $output 'metric-decisions' $decisions
        $decision='ALL_PRESCRIBED_WINDOWS_CAPTURED'
    }
} catch {
    $err=$_.ToString()
    throw
} finally {
    if($lease){$lease.Dispose()}
    $released=if($null -ne $heldAt){[DateTimeOffset]::Now.ToString('o')}else{$null}
    foreach($key in $keys){[Environment]::SetEnvironmentVariable($key,$old[$key],'Process')}
    Save $output 'batch' ([ordered]@{Head=$head;Tree=$tree;Decision=$decision;Formal=[bool]$RunFormal;
        ScoreStart=$scoredStart;HeldAt=$heldAt;ReleasedAt=$released;AllocationMeasured=$false;Sources=$source;
        Runs=$runs.ToArray();Anchors=$anchors;Pairs=$comparisons;MetricDecisions=$decisions;Error=$err})
}
Write-Output "$decision -- $output"
