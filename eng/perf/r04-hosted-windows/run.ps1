# Requires PowerShell 7 and the dedicated GitHub-hosted Windows job.
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
if(!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted-only fixture; do not start it on the local performance host.'}
$base='df84e3186af3559e700fb243f0c89bc9e1ad79e3'
$head='54fe4151a812734c6d546c4da5e94e474576be89'
$root=(Resolve-Path "$PSScriptRoot/../../..").Path
$fixture='test/SharpLink.LocalAllocation'
$results=Join-Path $env:RUNNER_TEMP 'r04-paced-receipts'
$src=@{A=(Join-Path $env:RUNNER_TEMP 'r04-paced-src-A');B=(Join-Path $env:RUNNER_TEMP 'r04-paced-src-B')}
foreach($p in @($results)+@($src.Values)){if(Test-Path -LiteralPath $p){throw "Refuse to reuse $p"};New-Item -ItemType Directory -Path $p | Out-Null}
$mask=[uint64]([Diagnostics.Process]::GetCurrentProcess()).ProcessorAffinity.ToInt64()
Add-Type -Path (Join-Path $PSScriptRoot 'WindowsPerfNative.cs')
$plan=[ordered]@{Rates=@(3200);CallsPerRelease=64;CalibrationCallsPerWindow=32768;CalibrationWindows=2;Headroom=0.80;
   FormalCallsPerArm=131072;WarmCalls=8192;AllocationSampling=$false;MinSpacingFraction=0.90;MaxOverrunFraction=0.005;MaxDebtFraction=0.01;
   MaxWakeLagIntervals=1;RateTolerance=0.01;CpuBudget=0.03;TailBudget=0.10;Order=@('AA-A1','AA-A2','ABBA-A1','ABBA-B2','ABBA-B3','ABBA-A4','BAAB-B1','BAAB-A2','BAAB-A3','BAAB-B4')}
$data=[ordered]@{Status='STARTED';Error=$null;Pins=@{A=$base;B=$head};Fixture=(git -C $root rev-parse HEAD);Runner=$env:RUNNER_ENVIRONMENT;
  Image=$env:ImageVersion;Run=$env:GITHUB_RUN_ID;Sdk=(dotnet --version);Mask=$mask;Mode='retry-custom-immediate-named-admit';Plan=$plan;
  Selected=$null;Cells=[ordered]@{};Pairs=[ordered]@{}}
function Save {ConvertTo-Json -InputObject $data -Depth 12 | Set-Content (Join-Path $results 'summary.json') -Encoding utf8}
function Build-Arm($role,$pin){
  $folder=$src[$role];$archive=Join-Path $env:RUNNER_TEMP "r04-calibrated-$role.tar"
  git -C $root archive --format=tar ("--output="+$archive) $pin
  if($LASTEXITCODE){throw "Could not archive $pin"}
  tar.exe -xf $archive -C $folder
  if($LASTEXITCODE){throw "Could not unpack $pin"}
  if(Test-Path -LiteralPath (Join-Path $folder $fixture)){throw "Product tree already contains fixture at $pin"}
  Copy-Item -LiteralPath (Join-Path $root $fixture) -Destination (Join-Path $folder 'test') -Recurse
  Push-Location $folder
  try {
    dotnet build "$fixture/SharpLink.LocalAllocation.csproj" -c Release -m:3 --disable-build-servers --nologo 2>&1 |
      Tee-Object -FilePath (Join-Path $results "build-$role.log")|Out-Host
    if($LASTEXITCODE){throw "Build failed: $role"}
  }finally{Pop-Location}
}

function Decode-Window($x,$y,$freq,$target,$n){
  if($x.Expected -ne $n -or $y.Expected -ne $n -or $x.Completed -ne $n -or $x.Success -ne $n -or $x.Latency.Count -ne $n -or
     $x.Admission.Acquired -ne 2*$n -or $x.Admission.Reported -ne 2*$n -or $x.Admission.RemoteFailed -ne $n -or $x.Admission.Bad -ne 0 -or
     $x.Policy.Calls -ne $n -or $x.Policy.Bad -ne 0 -or $y.Service.Calls -ne 2*$n -or $y.Service.FailedFirst -ne $n -or $y.Service.BackoffSeen -ne 0){
    throw 'True c8 immediate Retry admission counts failed'
  }
  $p=$x.Pacing;$i=[long][Math]::Floor($freq*$plan.CallsPerRelease/[double]$target)
  $min=[long][Math]::Floor($i*$plan.MinSpacingFraction)
  $rows=$p.Ledger;$count=$rows.Count
  if($p.Target -ne $target -or $p.IntervalTicks -ne $i -or $p.MinSpacingTicks -ne $min -or
     $p.Releases -ne $count -or $count*$plan.CallsPerRelease -ne $n){throw 'Missing release ledger or target mismatch'}
  [long]$due=0;[long]$previousStart=0;[long]$previousFinish=0;[long]$actualMin=[long]::MaxValue
  [long]$debt=0;[long]$maxLag=0;$overruns=0;$lateWake=0;$longWork=0;$mixed=0;$both=0
  $durations=[long[]]::new($count);$lags=[long[]]::new($count)
  for($j=0;$j -lt $count;$j++){
    $r=$rows[$j]
    if($r.Due -ne $due -or $r.Start -lt $due -or $r.Start -lt $previousFinish -or $r.Finish -lt $r.Start){throw "Future or overlapping work at release $j"}
    if($j){$actualMin=[math]::Min($actualMin,[long]($r.Start-$previousStart))}
    $wake=$r.Start-$due;$work=$r.Finish-$r.Start;$durations[$j]=$work;$lags[$j]=$wake
    $maxLag=[math]::Max($maxLag,[long]$wake)
    $nominal=$due+$i;$next=[math]::Max([long]$nominal,[long]($r.Start+$min))
    if($r.Finish -gt $nominal){
      $overruns++;$next=[math]::Max($next,[long]($r.Finish+$i))
      if($wake -ge $i -and $work -gt $i){$both++}elseif($wake -ge $i){$lateWake++}elseif($work -gt $i){$longWork++}else{$mixed++}
    }
    if($next -ne $r.Next){throw "Unexpected rephase at release $j"}
    $debt+=$next-$nominal;$due=$next;$previousStart=$r.Start;$previousFinish=$r.Finish
  }
  if($p.RephaseDebtTicks -ne $debt -or $p.Overruns -ne $overruns -or $p.ActualMinSpacingTicks -ne $actualMin -or
    [math]::Abs($p.MaxReleaseLagMs-$maxLag*1000.0/$freq) -gt 1e-6 -or $x.LogicalTicks -lt $due -or $x.Raw.WallTicks -lt $x.LogicalTicks){
    throw 'Release ledger does not reconcile to window wall time'
  }
  [array]::Sort($durations);[array]::Sort($lags)
  $idx=[int][math]::Ceiling($count*0.995)-1
  $q=$n*$freq/[double]$x.Raw.WallTicks
  $pace=[ordered]@{NoCatchUp=($actualMin -ge $min);Overrun=($overruns -le $count*$plan.MaxOverrunFraction);
     Debt=($debt -le $count*$i*$plan.MaxDebtFraction);ReleaseLag=($maxLag -le $plan.MaxWakeLagIntervals*$i);Rate=([math]::Abs($q/$target-1) -le $plan.RateTolerance)}
  if($x.Raw.CpuTicks -le 0 -or $y.Raw.CpuTicks -le 0){throw 'No CPU receipt from a measured peer'}
  [ordered]@{Kind=$x.Kind;N=$n;EffectiveQps=$q;WallSeconds=$x.Raw.WallTicks/[double]$freq;ClientCpuUs=$x.Raw.CpuTicks/10.0/$n;
    ServerCpuUs=$y.Raw.CpuTicks/10.0/$n;CpuUs=($x.Raw.CpuTicks+$y.Raw.CpuTicks)/10.0/$n;P99=$x.Latency.P99;P999=$x.Latency.P999;
    Releases=$count;Overruns=$overruns;WakeAloneSufficient=$lateWake;WorkAloneSufficient=$longWork;BothSufficient=$both;CombinedOnly=$mixed;
    PeriodMs=$i*1000.0/$freq;WorkP995Ms=$durations[$idx]*1000.0/$freq;WakeP995Ms=$lags[$idx]*1000.0/$freq;MaxWakeMs=$maxLag*1000.0/$freq;
    DebtFraction=$debt/[double]($count*$i);Pace=$pace;ValidPace=($false -notin $pace.Values);Headroom=($durations[$idx] -le $plan.Headroom*$i)}
}

function Run-Cell($label,$role,$phase,$rate){
  $folder=$src[$role];$dir=Join-Path $results $label;New-Item -ItemType Directory -Path $dir|Out-Null
  $exe=Join-Path $folder "$fixture/bin/Release/net10.0/SharpLink.Benchmarks.exe"
  $prefix='Local\R04Paced-'+[Guid]::NewGuid().ToString('N')+'-'
  $common=@($data.Mode,$dir,$prefix,$mask.ToString(),$phase,$rate.ToString())
  $server=$null;$client=$null
  try{
    $server=[WindowsPerfNative]::Launch($exe,(@('server')+$common),$folder,$mask)
    $ready=[Diagnostics.Stopwatch]::StartNew()
    while(!(Test-Path -LiteralPath (Join-Path $dir 'port.txt'))){
      if($server.HasExited -or $ready.Elapsed.TotalSeconds -gt 25){throw "Server not ready: $label"}
      Start-Sleep -Milliseconds 40
    }
    $client=[WindowsPerfNative]::Launch($exe,(@('client')+$common),$folder,$mask)
    if(!$client.WaitForExit(240000) -or $client.ExitCode -ne 0){throw "Client failed: $label (see peer error receipt)"}
    if(!$server.WaitForExit(15000) -or $server.ExitCode -ne 0){throw "Server did not drain: $label"}
  }finally{if($client){$client.Dispose()};if($server){$server.Dispose()}}
  $cx=Get-Content (Join-Path $dir 'client.json') -Raw | ConvertFrom-Json
  $sx=Get-Content (Join-Path $dir 'server.json') -Raw | ConvertFrom-Json
  $c=$cx.Meta;$s=$sx.Meta
  if($c.Mask -ne $mask -or $s.Mask -ne $mask -or $c.Mode -ne $data.Mode -or $s.Mode -ne $data.Mode -or $c.Concurrency -ne 8 -or $s.Concurrency -ne 8 -or
     $c.Frequency -ne $s.Frequency -or !$c.NamedEndpoint -or !$s.NamedEndpoint -or $c.PhysicalSession -ne $s.PhysicalSession -or
     $c.PhysicalSession -eq [Guid]::Empty.ToString() -or $c.LocalEndPoint -ne $s.RemoteEndPoint -or $c.RemoteEndPoint -ne $s.LocalEndPoint -or
     @($cx.Windows+$sx.Windows|Where-Object {!$_.Valid -or !$_.Raw.Initial.Empty -or !$_.Raw.Final.Empty}).Count){throw "Bad peer/session, work or drain receipt: $label"}
  $kinds=if($phase -eq 'calibrate'){@('warmup','stock-1','stock-2')}else{@('warmup','measured')}
  if(($cx.Windows.Kind -join ',') -ne ($kinds -join ',') -or ($sx.Windows.Kind -join ',') -ne ($kinds -join ',') -or
     $cx.Windows[0].Expected -ne $plan.WarmCalls -or $sx.Windows[0].Expected -ne $plan.WarmCalls){throw "Wrong window plan: $label"}
  $n=if($phase -eq 'calibrate'){$plan.CalibrationCallsPerWindow}else{$plan.FormalCallsPerArm}
  $z=@(for($j=1;$j -lt $kinds.Count;$j++){Decode-Window $cx.Windows[$j] $sx.Windows[$j] $c.Frequency $rate $n})
  $profile=[ordered]@{}
  foreach($k in 'Frequency','Framework','Runtime','Processors','Tiering','ServerGC','Protocol','Capabilities','RuntimeProfile','MeterInstruments','NegotiatedMaxFramePayloadBytes','StreamReceiveWindowBytes','ConnectionReceiveWindowBytes'){$profile[$k]=@($c.$k,$s.$k)}
  $cell=[ordered]@{Role=$role;Phase=$phase;Target=$rate;Session=$c.PhysicalSession;Profile=$profile;Windows=$z}
  $data.Cells[$label]=$cell;Save
  Write-Host "$label : target $rate, completed $($z.EffectiveQps -join ', ') logical RPC/s"
  $cell
}
function Pair($a,$b,[bool]$control){
  if((ConvertTo-Json $a.Profile -Compress) -cne (ConvertTo-Json $b.Profile -Compress)){throw 'Paired runtime/transport profile drift'}
  $x=$a.Windows[0];$y=$b.Windows[0];$q=$y.EffectiveQps/$x.EffectiveQps;$cpu=$y.CpuUs/$x.CpuUs
  $p99=@($y.P99.Low/[double]$x.P99.High;$y.P99.High/[double]$x.P99.Low)
  $p999=@($y.P999.Low/[double]$x.P999.High;$y.P999.High/[double]$x.P999.Low)
  $matched=$x.ValidPace -and $y.ValidPace -and [math]::Abs($q-1) -le $plan.RateTolerance
  $budget=$cpu -le 1+$plan.CpuBudget -and $p99[1] -le 1+$plan.TailBudget -and $p999[1] -le 1+$plan.TailBudget
  if($control){$budget=$budget -and $cpu -ge 1-$plan.CpuBudget -and $p99[0] -ge 1-$plan.TailBudget -and $p999[0] -ge 1-$plan.TailBudget}
  [ordered]@{Matched=$matched;WithinBudget=$budget;EffectiveQpsRatio=$q;CpuRatio=$cpu;P99Ratio=$p99;P999Ratio=$p999}
}
try{
  Save
  $diff=@(git -C $root diff --name-only $base $head -- src)
  if($LASTEXITCODE -or $diff.Count -ne 1 -or $diff[0] -ne 'src/SharpLink.Client/SharpLinkClient.Retry.cs'){throw 'Not an isolated product pair'}
  Build-Arm A $base; Build-Arm B $head
  foreach($rate in $plan.Rates){
    $cal=Run-Cell "CAL-A-$rate" A calibrate $rate
    if(@($cal.Windows|Where-Object {!$_.ValidPace -or !$_.Headroom}).Count -eq 0){$data.Selected=$rate;break}
  }
  if(!$data.Selected){$data.Status='INCONCLUSIVE_STOCK_CALIBRATION';return}
  $data.Status='RATE_FROZEN';Save
  foreach($label in ($plan.Order | Select-Object -First 2)){$null=Run-Cell $label A formal $data.Selected}
  $z=$data.Cells;$pairs=$data.Pairs
  $pairs.AA=Pair $z['AA-A1'] $z['AA-A2'] $true
  if(!$pairs.AA.Matched -or !$pairs.AA.WithinBudget){$data.Status='INCONCLUSIVE_AA_DRIFT';return}
  foreach($label in ($plan.Order | Select-Object -Skip 2)){$role=($label -split '-')[1].Substring(0,1);$null=Run-Cell $label $role formal $data.Selected}
  $pairs.AB1=Pair $z['ABBA-A1'] $z['ABBA-B2'] $false
  $pairs.BA1=Pair $z['ABBA-A4'] $z['ABBA-B3'] $false
  $pairs.BA2=Pair $z['BAAB-A2'] $z['BAAB-B1'] $false
  $pairs.AB2=Pair $z['BAAB-A3'] $z['BAAB-B4'] $false
  $data.Status=if(@($pairs.Values|Where-Object {!$_.Matched}).Count){'INCONCLUSIVE_UNMATCHED_PACE'}
     elseif(@($pairs.Values|Where-Object {!$_.WithinBudget}).Count){'MATCHED_PAIRED_BUDGET_MISS'}
     else{'MATCHED_PAIRED_PASS'}
}catch{$data.Status='ERROR';$data.Error=$_.ToString();throw}
finally{
  Save
  foreach($cellEntry in $data.Cells.GetEnumerator()){
    foreach($window in $cellEntry.Value.Windows){
      Write-Host "R04_WINDOW $($cellEntry.Key) $(ConvertTo-Json -InputObject $window -Depth 5 -Compress)"
    }
  }
  foreach($pairEntry in $data.Pairs.GetEnumerator()){
    Write-Host "R04_PAIR $($pairEntry.Key) $(ConvertTo-Json -InputObject $pairEntry.Value -Depth 5 -Compress)"
  }
  Write-Host "R04_DIAGNOSTIC $($data.Status)"
}
