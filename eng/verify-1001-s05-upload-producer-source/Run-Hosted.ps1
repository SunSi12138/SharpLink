$ErrorActionPreference='Stop'
if (!$IsLinux -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') { throw 'This formal harness is GitHub-hosted only.' }
$root = Join-Path $env:RUNNER_TEMP 's05-upload-producer-source-hosted-receipts'
if (Test-Path -LiteralPath $root) { throw "Existing receipts: $root" }
New-Item -Path $root -ItemType Directory | Out-Null
$shaA='e5998cf43a12c53816e5e608025789c2949b2f06'
$shaB='74f9d25cb8c92da5a533255c3e45f1ea0c5e31ad'
$treeA='1806c8fb3378e1da4dd788ef20d61c97e8344046'
$treeB='1dd3884a8127721fe1e01ac0a6d40b328be9509f'
$b=(Get-Location).Path
$a=Join-Path $env:RUNNER_TEMP 's05-upload-producer-source-stock'
$cells=[Collections.Generic.List[object]]::new()
$comparisons=[Collections.Generic.List[object]]::new()
function Save-Receipt($name,$object) { ConvertTo-Json -InputObject $object -Depth 12 | Set-Content -LiteralPath (Join-Path $root $name) -Encoding utf8 }
function Require-Exit([string]$name) { if ($LASTEXITCODE -ne 0) { throw "$name exit $LASTEXITCODE" } }
$stage='build'
$err=$null
$ru=$null
try {
    if ((git rev-parse "$shaA^{tree}") -ne $treeA -or (git rev-parse "$shaB^{tree}") -ne $treeB) { throw 'Unpinned product tree' }
    git diff --quiet $shaB HEAD -- . ':!eng/verify-1001-s05-upload-producer-source' ':!.github/workflows/verify-1001-s05-upload-producer-source-20261208.yml'
    Require-Exit 'exact candidate source check'
    $archive=Join-Path $env:RUNNER_TEMP 's05-upload-producer-source-stock.tar'
    git archive --format=tar "--output=$archive" $shaA
    Require-Exit 'export exact stock'
    New-Item -Path $a -ItemType Directory | Out-Null
    tar -xf $archive -C $a
    Require-Exit 'extract exact stock'

    $sdk=dotnet --version
    Require-Exit 'SDK'
    if ($sdk -ne '11.0.100') { throw "Unexpected SDK: $sdk" }
    $cpu=lscpu --json | ConvertFrom-Json -Depth 12
    Require-Exit 'lscpu'
    $cpuHz=[double](getconf CLK_TCK)
    Require-Exit 'getconf CLK_TCK'
    if ($cpuHz -le 0) { throw 'Invalid Linux system CPU clock rate' }
    Save-Receipt 'host.json' @{
        Runner=$env:RUNNER_NAME; RunnerEnvironment=$env:RUNNER_ENVIRONMENT; OS=[Environment]::OSVersion.VersionString; LinuxCpuHz=$cpuHz
        CPU=$cpu; SDK=$sdk; TieredCompilation=$env:DOTNET_TieredCompilation
        Base=$shaA; BaseTree=$treeA; Candidate=$shaB; CandidateTree=$treeB; Validation=$env:GITHUB_SHA
    }
    $arms=@{A=$a;B=$b}
    foreach ($arm in @('A','B')) {
        $checkout=$arms[$arm]
        $path=Join-Path $checkout 'test/SharpLink.S04Allocation'
        if (Test-Path -LiteralPath $path) { throw "Existing probe: $path" }
        New-Item -Path $path -ItemType Directory | Out-Null
        foreach ($f in @('Program.cs','UploadProbe.cs','SharpLink.S04Allocation.csproj')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot "fixture/$f") -Destination $path
        }
        Push-Location -LiteralPath $checkout
        try {
            dotnet build test/SharpLink.S04Allocation/SharpLink.S04Allocation.csproj -c Release -m:2 --nologo --disable-build-servers 2>&1 |
                Tee-Object -FilePath (Join-Path $root "build-$arm.log")
            Require-Exit "build $arm"
        } finally { Pop-Location }
    }
    function Measure-Cell([string]$label,[string]$arm,[string]$mode,[int]$credit,[int]$items) {
        $bin=Join-Path $arms[$arm] 'test/SharpLink.S04Allocation/bin/Release/net10.0/SharpLink.Benchmarks.dll'
        $receipt=Join-Path $root "$label.json"
        dotnet $bin "$mode" "$credit" "$items" $receipt 2>&1 | Tee-Object -FilePath (Join-Path $root "$label.log") | Out-Host
        Require-Exit $label
        $j=Get-Content -LiteralPath $receipt -Raw|ConvertFrom-Json
        if ($j.Mode -ne $mode -or $j.Runtime -ne '10.0.15' -or $j.Count -ne $items -or $j.StreamCredit -ne $credit -or $j.N -ne 2359296 -or
            $j.CreditAfterEveryDrain -ne 16777216 -or $j.ClientCreditAfterEveryDrain -ne 16777216 -or
            ($j.Qualification.NaturalPeakSendWaiters -gt 0) -ne ($credit -eq 4) -or
            $j.Qualification.StagedWireWaiters -ne [int]($credit -eq 4) -or
            $j.Qualification.StagedBytes -ne (4*[int]($credit -eq 4)) -or
            $j.Qualification.StagedBudgetWaiters -ne 0 -or
            $j.Qualification.StagedProduced -ne $(if ($credit -eq 4) { 3 } else { 8 }) -or
            $j.Qualification.StagedExits -ne $(if ($credit -eq 4) { 0 } else { 1 }) -or
            $j.Qualification.NaturalCalls -ne 4096 -or
            $j.Qualification.Samples -lt 1 -or $j.Qualification.SourceEnumerations -ne 4096 -or
            $j.Qualification.SourceExits -ne 4096 -or
            $j.MeasuredSourceEnumerations -ne ($j.N+$j.LatencyN) -or
            $j.MeasuredSourceExits -ne $j.MeasuredSourceEnumerations -or
            $j.LatencyN -ne 2359296 -or $j.Warm -ne 524288 -or $j.WarmBatchN -ne 131072 -or $j.WarmBatches -ne 4 -or $j.Concurrency -ne 4 -or $j.Blocks.Count -ne 36 -or
            $j.LatencyBlocks.Count -ne 36 -or $j.ProcessorCount -ne 4) {
            throw "Wrong actual hosted mode, producer receipts or credit counters: $label"
        }
        if (($j.Blocks|Measure-Object Calls -Sum).Sum -ne $j.N -or
            ($j.LatencyBlocks|Measure-Object Calls -Sum).Sum -ne $j.LatencyN -or
            ($j.Blocks|Measure-Object Bytes -Sum).Sum -ne $j.Bytes -or
            @($j.Blocks|Where-Object { $_.EndAllocated-$_.StartAllocated -ne $_.Bytes }).Count -gt 0 -or
            ($j.Blocks|Measure-Object WallTicks -Sum).Sum -ne $j.WallTicks -or
            ($j.Blocks|Measure-Object UserTicks -Sum).Sum -ne $j.UserTicks -or
            ($j.Blocks|Measure-Object KernelTicks -Sum).Sum -ne $j.KernelTicks -or
            $j.UserTicks + $j.KernelTicks -ne $j.CpuTicks -or $j.CpuTicks -lt 50000000) {
            throw "Inconsistent fixed-block counters: $label"
        }
        $settings=[pscustomobject]@{Frequency=$j.Frequency; Affinity=$j.Affinity; ProcessorCount=$j.ProcessorCount
            ServerGC=$j.ServerGC; GCLatencyMode=$j.GCLatencyMode}
        if ($null -eq $script:ru) { $script:ru=$settings }
        if ($settings.Frequency -ne $script:ru.Frequency -or $settings.Affinity -ne $script:ru.Affinity -or
            $settings.ServerGC -ne $script:ru.ServerGC -or $settings.GCLatencyMode -ne $script:ru.GCLatencyMode) {
            throw "Guest configuration changed in $label"
        }
        $cell=[pscustomobject]@{
            Label=$label; Arm=$arm; Mode=$mode; ItemsPerStream=$items; StreamCredit=$credit; N=$j.N
            BPerRpc=$j.Bytes/$j.N; QPS=$j.N*$j.Frequency/$j.WallTicks
            CpuUs=$j.CpuTicks/$j.N/10; P99Us=$j.P99Ticks*1e6/$j.Frequency
            UserUs=$j.UserTicks/$j.N/10; KernelUs=$j.KernelTicks/$j.N/10
            GuestIdlePct=100*$j.GuestIdleJiffies/$j.GuestTotalJiffies
            GuestStealPct=100*$j.GuestStealJiffies/$j.GuestTotalJiffies
            GuestOtherCpuPct=100*($j.GuestTotalJiffies-$j.GuestIdleJiffies-$j.GuestStealJiffies-$j.CpuTicks*$cpuHz/1e7)/$j.GuestTotalJiffies
        }
        $cells.Add($cell)
        Save-Receipt 'cells.json' @($cells.ToArray())
        Write-Host ('{0}: {1:F3} B/RPC, {2:F1} QPS, {3:F2} CPU us/RPC, p99 {4:F2} us' -f
            $label,$cell.BPerRpc,$cell.QPS,$cell.CpuUs,$cell.P99Us)
        return $cell
    }
    function Compare-Cells($label,$base,$test,[bool]$aa) {
        $delta=$test.BPerRpc-$base.BPerRpc
        $qps=$test.QPS/$base.QPS
        $cpu=$test.CpuUs/$base.CpuUs
        $tail=$test.P99Us/$base.P99Us
        if ($aa) {
            $script:aaByteNoise=[math]::Max($script:aaByteNoise,[math]::Abs($delta))
            $ok=[math]::Abs($delta) -le 32 -and $qps -ge 0.98 -and $qps -le 1.02 -and
                $cpu -ge 0.98 -and $cpu -le 1.02 -and $tail -ge 0.90 -and $tail -le 1.10
        } else {
            $allocationOk = $delta -lt -[Math]::Max(128, 2*$script:aaByteNoise)
            $ok=$allocationOk -and $qps -ge 0.97 -and $cpu -le 1.03 -and $tail -le 1.05
        }
        $result=[pscustomobject]@{Label=$label; Baseline=$base.Label; Test=$test.Label; Pass=$ok; DeltaB=$delta; QPSRatio=$qps; CpuRatio=$cpu; P99Ratio=$tail; UserCpuRatio=$test.UserUs/$base.UserUs; KernelCpuRatio=$test.KernelUs/$base.KernelUs}
        $comparisons.Add($result)
        Save-Receipt 'comparisons.json' @($comparisons.ToArray())
        if (!$ok) { throw "$label exceeded the frozen limits; first stop" }
    }
    foreach ($shape in @(@{Mode="upload";Credit=4},@{Mode="upload";Credit=1048576})) {
        $mode=$shape.Mode; $credit=$shape.Credit
        $items=8
        $script:aaByteNoise=0
        $stage="${mode}-credit$credit-AA"
        $a1=Measure-Cell "${mode}-credit$credit-A1" A $mode $credit $items
        $a2=Measure-Cell "${mode}-credit$credit-A2" A $mode $credit $items
        Compare-Cells $stage $a1 $a2 $true
        $stage="${mode}-credit$credit-AB"
        $b1=Measure-Cell "${mode}-credit$credit-B1" B $mode $credit $items
        Compare-Cells $stage $a2 $b1 $false
        $stage="${mode}-credit$credit-BA"
        $b2=Measure-Cell "${mode}-credit$credit-B2" B $mode $credit $items
        $a3=Measure-Cell "${mode}-credit$credit-A3" A $mode $credit $items
        $stage="${mode}-credit$credit-drift"
        Compare-Cells $stage $a2 $a3 $true
        $stage="${mode}-credit$credit-BA"
        Compare-Cells $stage $a3 $b2 $false
    }
    $stage='passed'
} catch {
    $err=$_.ToString()
    Write-Host "$stage : $err"
} finally {
    Save-Receipt 'result.json' @{
        Stage=$stage; Error=$err; Cells=$cells.ToArray(); Comparisons=$comparisons.ToArray()
        Guest=$ru; Baseline=$shaA; Candidate=$shaB
    }
}
if ($err) { exit 2 }
