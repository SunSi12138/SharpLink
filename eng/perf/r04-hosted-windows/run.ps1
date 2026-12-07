$ErrorActionPreference='Stop'
if(!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'This paced comparison is hosted-only.'}
$base='6274967a9eb497abe38749debb73affa73cca917'
$product='75aa0524f717c72291242748a666432292ec4cdc'
$root=(Get-Location).Path
git diff --exit-code $product HEAD -- src test/SharpLink.UnitTests
if($LASTEXITCODE -ne 0){throw 'The product candidate differs from the original R04 revision'}
$fixture='test/SharpLink.LocalAllocation'
$archive=Join-Path $env:RUNNER_TEMP 'r04-paced-base.tar'
$baseline=Join-Path $env:RUNNER_TEMP 'r04-paced-base'
$results=Join-Path $env:RUNNER_TEMP 'r04-paced-receipts'
foreach($n in @($baseline,$results)){[void][IO.Directory]::CreateDirectory($n)}
git archive --format=tar ("--output="+$archive) $base
if($LASTEXITCODE -ne 0){throw 'Could not export exact stock source'}
tar.exe -xf $archive -C $baseline
if($LASTEXITCODE -ne 0){throw 'Could not unpack exact stock source'}
Copy-Item -LiteralPath (Join-Path $root $fixture) -Destination (Join-Path $baseline 'test') -Recurse
Add-Type -Path (Join-Path $PSScriptRoot 'WindowsPerfNative.cs')
[uint64]$mask=([Diagnostics.Process]::GetCurrentProcess()).ProcessorAffinity.ToInt64()
$data=[ordered]@{Base=$base;Product=$product;Ref=(git rev-parse HEAD);Runner=$env:RUNNER_ENVIRONMENT;Image=$env:ImageVersion;SDK=(dotnet --version);
    Scope='fixed logical completion rate, real admitted Retry over named TCP c8, separate peer processes';Mode='retry-custom-immediate-named-admit';Mask=$mask;
    Plan=[ordered]@{Concurrency=8;Target=5000;CallsPerRelease=64;RawN=65536;RawWindows=2;TailN=131072;AllocationSampling=$false;
      MinStartSpacingFraction=0.90;MaxOverrunFraction=0.005;MaxRephaseDebtFraction=0.01;MaxReleaseLagIntervals=1;RateTolerance=0.01};
    Cells=[ordered]@{};Gates=[ordered]@{};Status='STARTED';Error=$null}
function Save { ConvertTo-Json -InputObject $data -Depth 14 | Set-Content -LiteralPath (Join-Path $results 'summary.json') -Encoding utf8 }
function Read-Json($path){Get-Content -LiteralPath $path -Raw|ConvertFrom-Json}
function Hist-Ratio($a,$b){[ordered]@{Low=$b.Low/[double]$a.High;High=$b.High/[double]$a.Low}}
function Build($role,$folder){
 dotnet build (Join-Path $folder "$fixture/SharpLink.LocalAllocation.csproj") -c Release -m:3 --disable-build-servers --nologo 2>&1|
   Tee-Object -FilePath (Join-Path $results "build-$role.log")|Out-Host
 if($LASTEXITCODE -ne 0){throw "Build failed: $role"}
}
function Run-Cell($label,$folder){
 $dir=Join-Path $results $label;[void][IO.Directory]::CreateDirectory($dir)
 $exe=Join-Path $folder "$fixture/bin/Release/net10.0/SharpLink.Benchmarks.exe"
 $events='Local\R04Paced-'+[Guid]::NewGuid().ToString('N')+'-'
 $server=$null;$client=$null
 try{
  $server=[WindowsPerfNative]::Launch($exe,@('server',$data.Mode,$dir,$events,$mask.ToString(),'formal'),$folder,$mask)
  $ready=[Diagnostics.Stopwatch]::StartNew()
  while(!(Test-Path -LiteralPath (Join-Path $dir 'port.txt'))){
    if($server.HasExited -or $ready.Elapsed.TotalSeconds -gt 25){throw "Server did not become ready: $label"}
    Start-Sleep -Milliseconds 40
  }
  $client=[WindowsPerfNative]::Launch($exe,@('client',$data.Mode,$dir,$events,$mask.ToString(),'formal'),$folder,$mask)
  if(!$client.WaitForExit(180000) -or $client.ExitCode -ne 0){throw "Client failed: $label"}
  if(!$server.WaitForExit(15000) -or $server.ExitCode -ne 0){throw "Server did not drain: $label"}
 }finally{
  foreach($p in @($client,$server)){
   if($p){try{if(!$p.HasExited){$p.Kill();$p.WaitForExit()}}finally{$p.Dispose()}}
  }
 }
 $c=Read-Json (Join-Path $dir 'client.json')
 $s=Read-Json (Join-Path $dir 'server.json')
 if($c.Meta.Mask -ne $mask -or $s.Meta.Mask -ne $mask -or
    $c.Meta.PhysicalSession -ne $s.Meta.PhysicalSession -or $c.Meta.PhysicalSession -eq [Guid]::Empty.ToString() -or
    $c.Meta.LocalEndPoint -ne $s.Meta.RemoteEndPoint -or $s.Meta.LocalEndPoint -ne $c.Meta.RemoteEndPoint -or
    !$c.Meta.NamedEndpoint -or !$s.Meta.NamedEndpoint -or
    @($c.Windows+$s.Windows|Where-Object {!$_.Valid}).Count){throw "Invalid named physical TCP session or per-window admission/drain witness in $label"}
 $rc=@($c.Windows|Where-Object Kind -like 'raw-*');$rs=@($s.Windows|Where-Object Kind -like 'raw-*')
 $tc=$c.Windows|Where-Object Kind -eq latency;$ts=$s.Windows|Where-Object Kind -eq latency
 if($rc.Count -ne $data.Plan.RawWindows -or $rs.Count -ne $data.Plan.RawWindows -or $tc.Latency.Count -ne $data.Plan.TailN){
  throw "Wrong window plan: $label"
 }
 function Decode-Window($cwindow,$swindow,$n) {
   if($cwindow.Completed -ne $n -or $cwindow.Success -ne $n -or $swindow.Expected -ne $n -or
      $cwindow.Admission.Acquired -ne 2*$n -or $cwindow.Admission.Reported -ne 2*$n -or
      $cwindow.Admission.RemoteFailed -ne $n -or $cwindow.Policy.Calls -ne $n -or $cwindow.Policy.Bad -ne 0 -or
      $swindow.Service.FailedFirst -ne $n -or $cwindow.Pacing.Target -ne $data.Plan.Target -or
      $cwindow.Pacing.Releases*$data.Plan.CallsPerRelease -ne $n){throw "Wrong attempt, report, or pacing counts: $label"}
   $time=$cwindow.Raw.WallTicks/[double]$c.Meta.Frequency
   $rate=$n/$time
   $p=$cwindow.Pacing
   $interval=[long][Math]::Floor($c.Meta.Frequency * $data.Plan.CallsPerRelease / $data.Plan.Target)
   if ($p.IntervalTicks -ne $interval -or $p.MinSpacingTicks -ne [Math]::Floor($interval * $data.Plan.MinStartSpacingFraction) -or
       @($p.Slips | Where-Object Overrun).Count -ne $p.Overruns -or
       [long]($p.Slips.DebtTicks | Measure-Object -Sum).Sum -ne $p.RephaseDebtTicks -or
       @($p.Slips | Where-Object { $_.Release -lt 0 -or $_.Release -ge $p.Releases -or $_.DebtTicks -le 0 -or
          $_.StartLagTicks -lt 0 -or $_.FinishFromDueTicks -lt $_.StartLagTicks -or
          $_.Overrun -ne ($_.FinishFromDueTicks -gt $interval) -or
          $_.DebtTicks -ne [Math]::Max(0,[Math]::Max($_.StartLagTicks+$p.MinSpacingTicks-$interval,
              $(if($_.Overrun){$_.FinishFromDueTicks}else{0}))) }).Count) {throw "Pacing audit receipt mismatch: $label"}
   $paceChecks=[ordered]@{
     NoCatchup=($p.ActualMinSpacingTicks -ge $p.MinSpacingTicks)
     OverrunCount=($p.Overruns -le $p.Releases*$data.Plan.MaxOverrunFraction)
     RephaseDebt=($p.RephaseDebtTicks -le $p.Releases*$interval*$data.Plan.MaxRephaseDebtFraction)
     ReleaseLag=($p.MaxReleaseLagMs -le 1000*$data.Plan.MaxReleaseLagIntervals*$interval/$c.Meta.Frequency)
     Rate=([Math]::Abs($rate/$data.Plan.Target-1) -le $data.Plan.RateTolerance)
   }
   [ordered]@{N=$n;Wall=$time;QPS=$rate;DigestedPace=$p;CpuTicks=$cwindow.Raw.CpuTicks+$swindow.Raw.CpuTicks;
     PaceChecks=$paceChecks;ValidPace=($false -notin $paceChecks.Values)}
 }
 $windows=for($i=0;$i -lt $rc.Count;$i++){Decode-Window $rc[$i] $rs[$i] $data.Plan.RawN}
 $tail=Decode-Window $tc $ts $data.Plan.TailN
 $n=($windows.N|Measure-Object -Sum).Sum
 $profile=[ordered]@{}
 foreach($key in 'Framework','Runtime','Processors','Tiering','ServerGC','Protocol','Capabilities','RuntimeProfile','MeterInstruments'){
    $profile[$key]=@($c.Meta.$key,$s.Meta.$key)
 }
 $row=[ordered]@{Profile=$profile;Raw=@($windows);Tail=$tail;N=$n;QPS=$n/($windows.Wall|Measure-Object -Sum).Sum;
   CPU=($windows.CpuTicks|Measure-Object -Sum).Sum/10/$n;
   ValidPace=($tail.ValidPace -and @($windows|Where-Object {!$_.ValidPace}).Count -eq 0);
   P99=$tc.Latency.P99;P999=$tc.Latency.P999}
 $data.Cells[$label]=$row;Save
 Write-Host "${label}: $($row.QPS)/s, CPU $($row.CPU) us/RPC, pace=$($row.ValidPace)"
 $row
}
function Read-Pair($a,$b){
 if((ConvertTo-Json $a.Profile -Compress) -cne (ConvertTo-Json $b.Profile -Compress)){throw 'Inconsistent pinned peer profile'}
 $r=[ordered]@{ValidPace=($a.ValidPace -and $b.ValidPace);RateRatio=$b.QPS/$a.QPS;CpuRatio=$b.CPU/$a.CPU;
     P99=(Hist-Ratio $a.P99 $b.P99);P999=(Hist-Ratio $a.P999 $b.P999)}
 $r.ValidRate=$r.ValidPace -and $r.RateRatio -ge 0.99 -and $r.RateRatio -le 1.01
 $r
}
function Candidate-Pass($r){$r.ValidRate -and $r.CpuRatio -le 1.03 -and $r.P99.High -le 1.10 -and $r.P999.High -le 1.10}
try{
 Build A $baseline;Build B $root
 $a1=Run-Cell 'AA-A1' $baseline
 $a2=Run-Cell 'AA-A2' $baseline
 $aa=Read-Pair $a1 $a2
 $aa.Valid=$aa.ValidRate -and $aa.CpuRatio -ge 0.97 -and $aa.CpuRatio -le 1.03 -and
    $aa.P99.Low -ge 0.90 -and $aa.P99.High -le 1.10 -and $aa.P999.Low -ge 0.90 -and $aa.P999.High -le 1.10
 $data.Gates.AA=$aa;Save
 $abA=Run-Cell 'AB-A' $baseline
 $abB=Run-Cell 'AB-B' $root
 $ab=Read-Pair $abA $abB
 $ab.Valid=Candidate-Pass $ab;$data.Gates.AB=$ab;Save
 $baB=Run-Cell 'BA-B' $root
 $baA=Run-Cell 'BA-A' $baseline
 $ba=Read-Pair $baA $baB
 $ba.Valid=Candidate-Pass $ba;$data.Gates.BA=$ba
 $data.Status=if(!$aa.Valid){'INCONCLUSIVE_PACED_AA_ALL_ARMS_RETAINED'}
   elseif(!$ab.Valid -or !$ba.Valid){'PACED_PAIRED_BUDGET_EXCEEDED'}
   else{'PACED_PAIRED_PASS'}
}catch{$data.Status='ERROR';$data.Error=$_.ToString();throw}
finally{Save;Write-Host $data.Status}
