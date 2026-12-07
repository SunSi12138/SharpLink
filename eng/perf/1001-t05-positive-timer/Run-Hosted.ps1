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
$root = Join-Path $OutputBase "transport-t05-native1-split-$Lane"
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
$spec = [ordered]@{Profile='shm-batch-native1-c8'; Fixture='SharpLink.LocalAllocation'; N=4096; Blocks=4; Warmup=4096
    AuditN=1024; C=8; ConfiguredLatencyMs=2; NativeDueMs=1; Threshold=16384}
$limits = [ordered]@{MinQpsRatio=0.97; MaxCpuRatio=1.03; MaxStockSpread=0.03;
    ProbeSamples=16; ProbeAgreement=13; FineAtMostMs=4.0; CoarseAtLeastMs=8.0;
    MinimumMatchedBlocks=3; MinimumCpuSecondsPerArm=1.5;
    MinNativeOnePerRpc=0.08; MinOneOfAllTimedEnds=0.90; MaxExposureDeltaPerRpc=0.018}
$cells = [Collections.Generic.List[object]]::new()
$audits = [Collections.Generic.List[object]]::new()
$witness = @()
$decision = 'INCOMPLETE'
$failure = $null

function Save-Json($name, $value) {
    ConvertTo-Json -InputObject $value -Depth 19 | Set-Content -LiteralPath (Join-Path $receipts $name) -Encoding utf8
}

function Build-Arm([string]$arm,[bool]$audit=$false) {
    $label=if ($audit) { "$arm-audit" } else { $arm }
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
        if ($audit) { & (Join-Path $PSScriptRoot 'Add-NativeAudit.ps1') -Root $path -Arm $arm }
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

function Get-Probe($samples,[double]$frequency) {
    if (@($samples).Count -ne $limits.ProbeSamples -or @($samples | Where-Object { $_ -le 0 }).Count) {
        throw 'Missing external native one-shot probe samples'
    }
    $ms = @($samples | ForEach-Object { 1000.0 * $_ / $frequency })
    $fine = @($ms | Where-Object { $_ -le $limits.FineAtMostMs }).Count
    $coarse = @($ms | Where-Object { $_ -ge $limits.CoarseAtLeastMs }).Count
    $ordered = @($ms | Sort-Object)
    [pscustomobject]@{
        Mode=if($coarse -ge $limits.ProbeAgreement){'coarse'}elseif($fine -ge $limits.ProbeAgreement){'fine'}else{'mixed'}
        MedianMs=($ordered[7]+$ordered[8])/2.0
        Fine=$fine;Coarse=$coarse
    }
}

function Get-Cadence($window,[double]$frequency) {
    $before=Get-Probe $window.CadenceBefore $frequency
    $after=Get-Probe $window.CadenceAfter $frequency
    [pscustomobject]@{
        Mode=if($before.Mode -eq $after.Mode){$before.Mode}else{'mixed'}
        Before=$before
        After=$after
    }
}

function Invoke-Cell([string]$exe, [string]$name, [string]$arm, [bool]$audit=$false) {
    $mode = if ($audit) { 'hosted-split-audit' } else { 'hosted-split' }
    $folder = Join-Path $receipts $name
    [void][IO.Directory]::CreateDirectory($folder)
    $prefix = 'Local\SharpLinkHostedTransport-' + [guid]::NewGuid().ToString('N') + '-'
    $s = $null; $c = $null
    try {
        $s = Start-Peer $exe server $folder $prefix $mode
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(25)
        while (!(Test-Path -LiteralPath (Join-Path $folder 'endpoint.txt'))) {
            if ($s.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline) { throw "$name server did not become ready" }
            Start-Sleep -Milliseconds 35
        }
        $c = Start-Peer $exe client $folder $prefix $mode
        if (!$c.WaitForExit(300000)) {
            $last = (Get-Content -LiteralPath (Join-Path $folder 'client.progress.txt') -ErrorAction SilentlyContinue)
            throw "$name client exceeded the 300s liveness cap; client progress: $last"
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
    $blockCount = if ($audit) { 1 } else { $spec.Blocks }
    $expected = @('cold','warmup','warm-control','warm-injection','control','injection') + @(1..$blockCount | ForEach-Object { "raw-$_" })
    if ($cj.Meta.Pid -ne $cp -or $sj.Meta.Pid -ne $sp -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        $cj.SystemClock -ne $true -or $sj.SystemClock -ne $true -or
        $cj.PositiveItem -ne ($arm -eq 'B') -or $sj.PositiveItem -ne ($arm -eq 'B') -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        $cj.Meta.Mask -ne $sj.Meta.Mask -or $cj.Meta.Processors -ne $sj.Meta.Processors -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        ($cj.Windows.Kind -join ',') -ne ($expected -join ',') -or ($sj.Windows.Kind -join ',') -ne ($expected -join ',') -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            ($_.BatchMaxLatencyMs -ne $spec.ConfiguredLatencyMs -or $_.BatchSizeThreshold -ne $spec.Threshold) -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $n=if($audit){$spec.AuditN}else{$spec.N}
    $hz=$cj.Meta.Frequency
    $blocks = for($i=1;$i -le $blockCount;$i++){
        $a=$cj.Windows[5+$i];$b=$sj.Windows[5+$i]
        if ($a.Kind -ne "raw-$i" -or $b.Kind -ne "raw-$i" -or $a.Success -ne $n -or
            $b.Handler.Calls -ne $n -or $a.Expected -ne $n -or $b.Expected -ne $n -or
            $a.LogicalTicks -le 0 -or !$a.Raw.Final.SharedMemoryReadWait -or !$b.Raw.Final.SharedMemoryReadWait -or
            $a.Raw.CpuTicks -le 0 -or $b.Raw.CpuTicks -le 0) {
            throw "$name raw-$i has no exact completions, physical drain or usable CPU totals"
        }
        $clientMode=Get-Cadence $a $hz
        $serverMode=Get-Cadence $b $hz
        $exposure=foreach($entry in @(@{Role='client';Window=$a},@{Role='server';Window=$b})){
            $v=$entry.Window.NativeTimerAudit
            if (!$audit) {
                if ($null -ne $v) {throw "$name has an audit overlay in a measured peer"}
                continue
            }
            if (@($v).Count -ne 8 -or @($v|Where-Object {$_ -lt 0}).Count -ne 0) {
                throw "$name missing monotonic native measurements on $($entry.Role)"
            }
            $timed=$v[2]+$v[3]+$v[4]
            if ($v[0] -ne $v[2] -or $v[1] -ne $v[3]) {throw "$name native winners did not match pump flush decisions"}
            [pscustomobject]@{
                Role=$entry.Role;Completed=$n;NativeOne=$v[0];NativeOther=$v[1]
                NativeOnePerRpc=$v[0]/[double]$n;PumpImmediate=$v[4];ProducerWakes=$v[5]
                DropsBeforeLower=$v[6];WinsBeforeNativeUpper=$v[7]
                NaturalShare=if($timed){$v[2]/[double]$timed}else{0.0}
                Valid=($timed -gt 0 -and $v[0] -ge ($limits.MinNativeOnePerRpc*$n) -and
                    $v[2]/[double]$timed -ge $limits.MinOneOfAllTimedEnds -and $v[7] -eq 0)
            }
        }
        [pscustomobject]@{
            Index=$i;Completed=$n;LogicalTicks=$a.LogicalTicks;ClientCpuTicks=$a.Raw.CpuTicks;ServerCpuTicks=$b.Raw.CpuTicks
            ClientBytes=$a.Raw.Bytes;ServerBytes=$b.Raw.Bytes;AfterLogicalBytes=$a.Raw.TailBytes+$b.Raw.TailBytes
            Qps=$n*[double]$hz/$a.LogicalTicks;CpuUsPerRpc=($a.Raw.CpuTicks+$b.Raw.CpuTicks)/(10.0*$n)
            Mode="$($clientMode.Mode)/$($serverMode.Mode)";ClientCadence=$clientMode;ServerCadence=$serverMode
            Exposure=@($exposure)
        }
    }
    [pscustomobject]@{
        Cell=$name;Arm=$arm;ProofOnly=$audit;Runtime=$cj.Meta.Runtime;Mask=$cj.Meta.Mask;Processors=$cj.Meta.Processors
        Frequency=$hz;Blocks=@($blocks);SystemClock=$cj.SystemClock;PositiveItems=@($cj.PositiveItem,$sj.PositiveItem)
        Cold=[ordered]@{Completed=$cj.Windows[0].Success;ClientBytes=$cj.Windows[0].Raw.Bytes;ServerBytes=$sj.Windows[0].Raw.Bytes}
    }
}

function Compare-Audit($a,$b,[string]$order){
    $rows = for($i=0;$i -lt 2;$i++){
        $x=$a.Blocks[0].Exposure[$i];$y=$b.Blocks[0].Exposure[$i]
        if ($x.Role -ne $y.Role){throw "$order exposure fixture mismatch"}
        [pscustomobject]@{Role=$x.Role;A=$x;B=$y;Comparable=($x.Valid -and $y.Valid -and
            [Math]::Abs($x.NativeOnePerRpc-$y.NativeOnePerRpc) -le $limits.MaxExposureDeltaPerRpc)}
    }
    [pscustomobject]@{Order=$order;Modes=@($a.Blocks[0].Mode,$b.Blocks[0].Mode);
        Rows=$rows;Comparable=(@($rows|Where-Object {!$_.Comparable}).Count -eq 0)}

}

try {
    $tree=(git -C $repo rev-parse "$base^{tree}")
    if ($LASTEXITCODE -ne 0 -or $tree -ne $expectedTree){throw 'The exact #1105 parent tree changed'}
    Save-Json 'host.json' ([ordered]@{
        Scope=if ($hosted) {'GitHub-hosted Windows, uninstrumented paired subjects and separate audited companions'} else {'Build-only preflight'}
        Lane=$Lane;Base=$base;ParentTree=$tree;ExactPRHead=$product;SourceHead=(git -C $repo rev-parse HEAD)
        Spec=$spec;Limits=$limits;RunId=$env:GITHUB_RUN_ID;RunAttempt=$env:GITHUB_RUN_ATTEMPT
        RunnerName=$env:RUNNER_NAME;ImageOS=$env:ImageOS;ImageVersion=$env:ImageVersion;Sdk=(dotnet --version)
        PerfOrder='AB then BA, each arm keeps one physical session through four steady slices; per-role native dispatch verified before and after every slice; all slices retained'
        Audit='Independent AB and BA companions first, same sessions/shape but separate builds; native 1ms timer wins must match timer-driven batch flushes. Candidate upper bound is post-Change native tick plus exact due; no before-bound win qualifies. Formal builds have no audit type.'
        Measure='Separate QPS/CPU follow-up: original P99 retained. Whole 4096-RPC process CPU/elapsed slices, external probes outside timed brackets; never manipulate host timer resolution.'
        Control='Primary coarse/coarse in both peers of both arms, same ordinal. Show all results, and check worst directional B CPU and QPS versus best directional stock CPU and QPS; A/A directional spread retained.'
    })
    git -C $repo diff --quiet $base HEAD -- src test/SharpLink.UnitTests
    if ($LASTEXITCODE -ne 0){throw 'Fixture changes stock product or existing unit tests'}
    git -C $repo archive --format=tar -o $archive $base
    if ($LASTEXITCODE -ne 0) {throw 'Cannot export exact parent tree'}
    $a0=Build-Arm A; $b0=Build-Arm B
    $ab=Build-Arm A $true; $bb=Build-Arm B $true
    if ($PrepareOnly) {$decision='PREPARE_OK'; return}

    $a1=Invoke-Cell $ab 'audit-01-AB-A' A $true; $audits.Add($a1)
    $b1=Invoke-Cell $bb 'audit-01-AB-B' B $true; $audits.Add($b1)
    $b2=Invoke-Cell $bb 'audit-02-BA-B' B $true; $audits.Add($b2)
    $a2=Invoke-Cell $ab 'audit-02-BA-A' A $true; $audits.Add($a2)
    $witness=@((Compare-Audit $a1 $b1 AB),(Compare-Audit $a2 $b2 BA))
    if (@($witness|Where-Object {!$_.Comparable}).Count) {$decision='HOSTED_NATIVE_EXPOSURE_MISMATCH';return}
    $cells.Add((Invoke-Cell $a0 '01-AB-A' A))
    $cells.Add((Invoke-Cell $b0 '01-AB-B' B))
    $cells.Add((Invoke-Cell $b0 '02-BA-B' B))
    $cells.Add((Invoke-Cell $a0 '02-BA-A' A))
    $decision='HOSTED_NATIVE_1MS_STEADY_CAPTURED'

} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Profile=$spec.Profile; HostClass=if ($hosted) {'github-hosted'} else {'prepare-only'}
        AuditCells=$audits.ToArray(); Witness=$witness; Cells=$cells.ToArray(); Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}