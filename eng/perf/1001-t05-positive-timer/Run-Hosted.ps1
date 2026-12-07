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
$root = Join-Path $OutputBase "transport-v4-timer-attribution-$Lane"
if (Test-Path -LiteralPath $root) { throw "Preserve existing receipts: $root" }
$receipts = Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)

$base = '1303378f6b5472841aaeb74bacd8e0aec6898e5a'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$patch = Join-Path $PSScriptRoot "$Lane.patch"
$archive = Join-Path $root 'stock.tar'
$env:DOTNET_TieredCompilation = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$spec = switch ($Lane) {
    'T02' { @{ Profile='shm-spill-c1';   Fixture='SharpLink.LocalAllocation';   N=32768;  Tail=16384; C=1; Smoke='--verify-spill' } }
    'T04' { @{ Profile='shm-oneway-timed'; Fixture='SharpLink.OneWayAllocation'; N=131072; Tail=65536; C=1; Smoke=$null } }
    'T05' { @{ Profile='shm-batch-5ms-c8';  Fixture='SharpLink.LocalAllocation';   N=4096;  Tail=4096;  C=8; Smoke='--verify-batch' } }
}
$cells = [Collections.Generic.List[object]]::new()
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
        & (Join-Path $PSScriptRoot 'Add-TimerAttribution.ps1') -Root $path -Arm $arm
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
    $info.Environment['DOTNET_EnableEventPipe'] = '1'
    $info.Environment['DOTNET_EventPipeOutputStreaming'] = '1'
    $info.Environment['DOTNET_EventPipeCircularMB'] = '40'
    $info.Environment['DOTNET_EventPipeOutputPath'] = Join-Path $folder "$role.nettrace"
    $info.Environment['DOTNET_EventPipeConfig'] = 'Microsoft-Windows-DotNETRuntime:4c14fccbd:5,Microsoft-DotNETCore-SampleProfiler:0:5,SharpLink-T05-Hosted-Timer-Attribution:ffffffffffffffff:5'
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

    foreach ($role in 'client','server') {
        $trace = Get-Item -LiteralPath (Join-Path $folder "$role.nettrace")
        if ($trace.Length -le 1024) { throw "$name missing $role EventPipe trace" }
    }
    $cj = Get-Content -Raw -LiteralPath (Join-Path $folder 'client.json') | ConvertFrom-Json
    $sj = Get-Content -Raw -LiteralPath (Join-Path $folder 'server.json') | ConvertFrom-Json
    $link = Get-Content -Raw -LiteralPath (Join-Path $folder 'endpoint.txt')
    $expected = 'cold,warmup,warm-control,warm-injection,control,injection,raw-1,raw-2,raw-3,latency'
    if ($cj.Meta.Pid -ne $cp -or $sj.Meta.Pid -ne $sp -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        $cj.SystemClock -ne $true -or $sj.SystemClock -ne $true -or
        $cj.PositiveItem -ne ($arm -eq 'B') -or $sj.PositiveItem -ne ($arm -eq 'B') -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        $cj.Meta.Mask -ne $sj.Meta.Mask -or $cj.Meta.Processors -ne $sj.Meta.Processors -or
        $cj.Meta.Frequency -le 0 -or $cj.Meta.Frequency -ne $sj.Meta.Frequency -or
        ($cj.Windows.Kind -join ',') -ne $expected -or ($sj.Windows.Kind -join ',') -ne $expected -or
        @(@($cj.Meta,$sj.Meta) | Where-Object {
            $_.Mode -ne $spec.Profile -or $_.Transport -ne 'Windows SHM' -or $_.SharedMemoryName -ne $link -or
            ($_.BatchMaxLatencyMs -ne 5 -or $_.BatchSizeThreshold -ne 16384) -or $_.Concurrency -ne $spec.C -or $_.Tiering -ne '0' -or
            $_.Architecture -ne 'X64' -or $_.Runtime -notlike '10.0.*'
        }).Count -or @($cj.Windows + $sj.Windows | Where-Object { !$_.Valid }).Count) {
        throw "$name did not verify the hosted SHM shape, controls, counts and drain"
    }
    $cw = @($cj.Windows | Where-Object Kind -Like 'raw-*')
    $sw = @($sj.Windows | Where-Object Kind -Like 'raw-*')
    $tail = $cj.Windows[-1].Latency
    if ($tail.Count -ne $spec.Tail -or $tail.P99.High -le 0 -or $tail.P999.High -ge [long]::MaxValue) {
        throw "$name missing usable tail window"
    }
    $n = 0L; $cb = 0L; $sb = 0L; $time = 0L; $ccpu = 0L; $scpu = 0L
    $clientPending = 0L
    $afterLogical = 0L
    $cs = @{Drains=0L;Bytes=0L;PendingWaits=0L;ArmAttempts=0L}
    $ss = @{Drains=0L;Bytes=0L;PendingWaits=0L}
    $windows = for ($i = 0; $i -lt 3; $i++) {
        $a = $cw[$i]; $b = $sw[$i]
        $handled = if ($Lane -eq 'T05') { $b.Handler.Calls } else { $b.Service.Calls }
        if ($a.Kind -ne $b.Kind -or $a.Success -ne $spec.N -or $a.Expected -ne $b.Expected -or $handled -ne $a.Success -or
            $a.LogicalTicks -le 0 -or !$a.Raw.Final.SharedMemoryReadWait -or !$b.Raw.Final.SharedMemoryReadWait -or
            ($Lane -eq 'T04' -and $a.ClientPending -le 0)) {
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
        $afterLogical += $a.Raw.TailBytes + $b.Raw.TailBytes
        ($a.Raw.Bytes + $b.Raw.Bytes) / [double]$a.Success
    }
    [pscustomobject]@{
        Cell=$name; Arm=$arm; Runtime=$cj.Meta.Runtime; Processors=$cj.Meta.Processors; Mask=$cj.Meta.Mask
        Completed=$n; Bytes=$cb+$sb; ClientBytes=$cb; ServerBytes=$sb; BPerRpc=($cb+$sb)/[double]$n; Raw=@($windows)
        Qps=$n*[double]$cj.Meta.Frequency/$time; ClientCpuTicks=$ccpu; ServerCpuTicks=$scpu; CpuUsPerRpc=($ccpu+$scpu)/(10.0*$n)
        P99Us=$tail.P99.High*1e6/$cj.Meta.Frequency; P999Us=$tail.P999.High*1e6/$cj.Meta.Frequency
        TimerWork=@(
            foreach ($role in 'client','server') {
                $wins = if ($role -eq 'client') { $cw } else { $sw }
                [pscustomobject]@{ Role=$role; Windows=@($wins | ForEach-Object { [ordered]@{Kind=$_.Kind; Counts=$_.TimerWork; CpuTicks=$_.Raw.CpuTicks} }) }
            }
        )
        TotalClientPending=$clientPending; SystemClock=$cj.SystemClock; PositiveItems=@($cj.PositiveItem,$sj.PositiveItem)
        Spill=@($cs,$ss); AfterLogicalBytes=$afterLogical
        Cold=[ordered]@{ Completed=$cj.Windows[0].Success; ClientBytes=$cj.Windows[0].Raw.Bytes; ServerBytes=$sj.Windows[0].Raw.Bytes }
    }
}

function Test-SameSetup($a,$b) {
    $a.Runtime -eq $b.Runtime -and $a.Processors -eq $b.Processors -and $a.Mask -eq $b.Mask -and $a.Completed -eq $b.Completed
}


try {
    $tree = (git -C $repo rev-parse "$base^{tree}")
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve pinned base tree.' }
    Save-Json 'host.json' ([ordered]@{
        Scope=if ($hosted) {'GitHub-hosted Windows, instrumented timer attribution only; not performance qualification'} else {'Build and functional preflight only'}
        Lane=$Lane; Base=$base; Tree=$tree; SourceHead=(git -C $repo rev-parse HEAD); Spec=$spec; RunId=$env:GITHUB_RUN_ID
        ClientLivenessCapSeconds=300; Progress='Last per-role physically drained window persisted outside allocation and CPU brackets'
        RunAttempt=$env:GITHUB_RUN_ATTEMPT; ImageOS=$env:ImageOS; ImageVersion=$env:ImageVersion; RunnerName=$env:RUNNER_NAME
        Attribution='Direct positive timer action counts, named raw-window EventPipe markers, both peers'; RuntimeList=@(dotnet --list-runtimes); Sdk=(dotnet --version); CpuTiming='Sum of two Process.TotalProcessorTime deltas per raw window'
        TraceOverhead='Thread sampling and atomic counters are enabled in both arms; no adoption decision uses this timing.'
    })
    git -C $repo diff --quiet $base HEAD -- src test/SharpLink.UnitTests
    if ($LASTEXITCODE -ne 0) { throw 'Validation checkout must not alter stock product or existing tests.' }
    git -C $repo archive --format=tar -o $archive $base
    if ($LASTEXITCODE -ne 0) { throw 'Unable to export the pinned base.' }
    $a0=Build-Arm 'A'
    $b0=Build-Arm 'B'
    if ($PrepareOnly) { $decision='PREPARE_OK'; return }

    $a1=Invoke-Cell $a0 '01-A' 'A'; $cells.Add($a1)
    $b1=Invoke-Cell $b0 '02-B' 'B'; $cells.Add($b1)
    if (!(Test-SameSetup $a1 $b1)) { throw 'Attribution peers have different effective inputs.' }
    $decision='HOSTED_TIMER_WORK_ATTRIBUTION'
} catch {
    $failure=$_.ToString()
    throw
} finally {
    Save-Json 'batch.json' ([ordered]@{Decision=$decision; Lane=$Lane; Base=$base; Profile=$spec.Profile; HostClass=if ($hosted) {'github-hosted'} else {'prepare-only'}
        Cells=$cells.ToArray(); Error=$failure})
    Write-Host "$decision; receipts: $receipts"
}