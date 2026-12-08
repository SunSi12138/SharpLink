param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [switch] $Verify
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or (!$Verify -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'))) {
    throw 'Formal measurement requires a GitHub-hosted Windows runner.'
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$out = [IO.Path]::GetFullPath($OutputDirectory)
$Stock = 'b19d6e964542f48fd9b82a814b31d8b59d85ebb8'
$PullRequestHead = '6f2a945ac3c9c5d4b31f93a0a6550d8d0b13d5ce'
$tree = '8eada3856cd33902250f5316006efc94f3dea2bd'
$fixture = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or (!$Verify -and $fixture -cne $env:GITHUB_SHA)) { throw 'Wrong validation checkout.' }
$Product = git -C $root rev-parse 'HEAD^'
if ($LASTEXITCODE -or (git -C $root rev-parse "$Product^1") -cne $Stock -or
    (git -C $root rev-parse "$Product^2") -cne $PullRequestHead -or (git -C $root rev-parse "$Product^{tree}") -cne $tree) {
    throw 'Wrong exact current-dev/product composition.'
}
$source = 'test/SharpLink.PacedAdmissionProof'
$fixtureFiles = @('.github/workflows/temporary-immediate-admission-success.yml','eng/perf/Run-PacedAdmissionPair.ps1',
    "$source/BatchClock.cs","$source/Peer.cs","$source/Program.cs","$source/PacedAdmissionProof.csproj")
$changed = @(git -C $root diff --name-only $Product $fixture)
if ($LASTEXITCODE -or (Compare-Object $changed $fixtureFiles -CaseSensitive)) { throw 'Non-fixture changes in the validation commit.' }
$serverChanges = @(git -C $root diff --name-only $Stock $Product)
if ($LASTEXITCODE -or ($serverChanges -join '|') -cne
    'src/SharpLink.Server/Admission/SharpLinkAdmissionController.cs|src/SharpLink.Server/SharpLinkServer.AdmissionDispatch.cs|src/SharpLink.Server/SharpLinkServer.InvocationDispatch.cs') {
    throw 'A shared stock client requires an exact server-only comparison.'
}
git -C $root diff --exit-code $fixture -- .
if ($LASTEXITCODE) { throw 'The isolated fixture checkout has uncommitted tracked changes.' }

$stockRoot = "$out-stock"
$archive = "$out-stock.tar"
foreach ($folder in @($out,$stockRoot,$archive)) {
    if (Test-Path -LiteralPath $folder) { throw "Use a new evidence destination: $folder" }
}
foreach ($folder in @($out,$stockRoot)) { [void][IO.Directory]::CreateDirectory($folder) }
$available = [Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64()
$clientMask = $serverMask = 0L
if (!$Verify) {
    $bits = @(0..62 | Where-Object { $available -band (1L -shl $_) } | Select-Object -First 4)
    if ($bits.Count -ne 4) { throw 'The split hosted profile requires four allowed logical CPUs.' }
    $clientMask = (1L -shl $bits[0]) -bor (1L -shl $bits[2])
    $serverMask = (1L -shl $bits[1]) -bor (1L -shl $bits[3])
}
$plan = [ordered]@{
    Stock = $Stock; Product = $Product; PullRequestHead = $PullRequestHead; ProductTree = $tree; Fixture = $fixture
    Scope = 'real named TCP c8; admitted no-queue plain Unary; one warm stock client and three distinct TCP sessions'
    Environment = $env:RUNNER_ENVIRONMENT; Computer = $env:COMPUTERNAME; Image = $env:ImageVersion
    AvailableAffinity = $available; ClientAffinity = $clientMask; ServerAffinity = $serverMask
    Runtime = '10.0.15'; Concurrency = 8; BatchSize = 64; Warm = 8192
    PeriodUs = 7500; CalibrationGroups = 640
    MinimumGroups = 1536; MaximumGroups = 4608; PlannedCpuSecondsPerWindow = 6.75; GroupQuantum = 256
    MaxBatchP995DuringCalibration = 0.85; MaxOverrunFraction = 0.005; MaxDebtFraction = 0.01
    MinSpacingFraction = 0.90; RateAttainmentTolerance = 0.01
    MinimumCpuSeconds = 9; MinimumElapsedSeconds = 3
    RateAndCpuBudget = 0.03; P99Budget = 0.05; P999Budget = 0.10; StockAllocationSpread = 12
    Opening = [ordered]@{'AA-A0'='A';'AA-C0'='Control';'AA-C1'='Control';'AA-A1'='A'}
    Paired = [ordered]@{'AB-A0'='A';'AB-B0'='B';'AB-B1'='B';'AB-A1'='A';'BA-B0'='B';'BA-A0'='A';'BA-A1'='A';'BA-B1'='B'}
}
$plan | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$out/plan.json"
$env:DOTNET_TieredCompilation = '0'
dotnet --info | Set-Content -LiteralPath "$out/dotnet-info.txt"
if ($LASTEXITCODE) { throw "dotnet info exited $LASTEXITCODE" }
git -C $root archive --format=tar "--output=$archive" $Stock
if ($LASTEXITCODE) { throw 'Could not archive exact stock source.' }
tar.exe -xf $archive -C $stockRoot
if ($LASTEXITCODE) { throw 'Could not unpack exact stock source.' }
[void][IO.Directory]::CreateDirectory("$stockRoot/$source")
foreach ($file in @('PacedAdmissionProof.csproj','BatchClock.cs','Peer.cs','Program.cs')) {
    Copy-Item -LiteralPath "$root/$source/$file" -Destination "$stockRoot/$source/$file"
}


function Build-Arm([string] $label, [string] $checkout) {
    Push-Location -LiteralPath $checkout
    try {
        dotnet build "$source/PacedAdmissionProof.csproj" -c Release -m:3 --disable-build-servers --nologo |
            Tee-Object -FilePath "$out/build-$label.txt" | Out-Host
        if ($LASTEXITCODE) { throw "Build of $label exited $LASTEXITCODE" }
    }
    finally { Pop-Location }
}

function Start-Peer([string] $label, [string] $checkout, [string] $role, [int[]] $ports = @()) {
    $options = [Diagnostics.ProcessStartInfo]::new()
    $options.FileName = (Get-Command dotnet -CommandType Application).Source
    $options.WorkingDirectory = $checkout
    $options.UseShellExecute = $false
    $options.CreateNoWindow = $true
    $options.RedirectStandardInput = $options.RedirectStandardOutput = $options.RedirectStandardError = $true
    $mode = if ($Verify) { '--verify' } else { '--hosted' }
    $mask = if ($role -eq 'client') { $clientMask } else { $serverMask }
    foreach ($argument in @('exec','--fx-version',$plan.Runtime,
        "$checkout/$source/bin/Release/net10.0/SharpLink.Benchmarks.dll",$role,$mode,[string]$mask)) {
        $options.ArgumentList.Add($argument)
    }
    foreach ($port in $ports) { $options.ArgumentList.Add([string]$port) }
    $process = [Diagnostics.Process]::Start($options)
    [pscustomobject]@{ Label = "$label-$role"; Process = $process; Err = $process.StandardError.ReadToEndAsync() }
}

function Close-Peer($peer) {
    if ($null -eq $peer) { return }
    try {
        if (!$peer.Process.HasExited) {
            $peer.Process.StandardInput.Close()
            if (!$peer.Process.WaitForExit(5000)) {
                $peer.Process.Kill()
                $peer.Process.WaitForExit()
            }
        }
        $peer.Err.GetAwaiter().GetResult() | Set-Content -LiteralPath "$out/$($peer.Label).stderr.txt"
    }
    finally { $peer.Process.Dispose() }
}

function Exchange($peer, [string] $command, [string] $kind, [string] $label) {
    if ($command) {
        $peer.Process.StandardInput.WriteLine($command)
        $peer.Process.StandardInput.Flush()
    }
    $pending = $peer.Process.StandardOutput.ReadLineAsync()
    $line = $pending.WaitAsync([TimeSpan]::FromSeconds(72)).GetAwaiter().GetResult()
    if (!$line) { throw "Missing $kind receipt from $($peer.Label), cell $label." }
    $line | Set-Content -LiteralPath "$out/$label.json"
    $receipt = $line | ConvertFrom-Json
    if ($receipt.Kind -ne $kind) { throw "Expected $kind from $($peer.Label)." }
    $receipt
}

function Start-Server([string] $label, [string] $checkout, [int] $route) {
    $server = Start-Peer $label $checkout 'server'
    try {
        $ready = Exchange $server '' 'ServerReady' "$label.server.ready"
        if ($ready.Pid -ne $server.Process.Id -or $ready.Runtime -ne $plan.Runtime -or $ready.Port -le 0 -or
            (!$Verify -and $ready.Affinity -ne $serverMask)) {
            throw "Invalid $label server identity or affinity."
        }
        [pscustomobject]@{ Label = $label; Route = $route; Server = $server; ServerReady = $ready; Ready = $null; Calls = 0 }
    }
    catch {
        Close-Peer $server
        throw
    }
}

function Confirm-Warm($arm) {
    $label = $arm.Label
    $ready = Exchange $driver '' 'Ready' "$label.client.ready"
    $warm = Exchange $arm.Server 'warm' 'ServerWarm' "$label.server.warm"
    $expected = if ($Verify) { 16 } else { $plan.Warm }
    if ($ready.Pid -ne $driver.Process.Id -or $ready.Pid -eq $arm.ServerReady.Pid -or $ready.Route -ne $arm.Route -or
        $ready.Runtime -ne $plan.Runtime -or $ready.Path -ne 'admitted' -or !$ready.Session -or
        [guid]$ready.Session -eq [guid]::Empty -or $ready.Frequency -le 0 -or $ready.ProcessorCount -le 0 -or
        (!$Verify -and $ready.Affinity -ne $clientMask) -or
        $ready.Frequency -ne $arm.ServerReady.Frequency -or $ready.ProcessorCount -ne $arm.ServerReady.ProcessorCount -or
        $ready.ServerGC -ne $arm.ServerReady.ServerGC -or $ready.Warm -ne $expected -or
        $ready.BatchSize -ne $plan.BatchSize -or $ready.Concurrency -ne $plan.Concurrency -or
        $warm.Invocations -ne $expected -or $warm.Deadline -or $warm.PrivateToken -ne ($label -ne 'B')) {
        throw "Invalid $label peer profile or admitted/no-token witness."
    }
    $arm.Ready = $ready
    $arm.Calls = $expected
}


function Read-Cell($peer, [string] $label, [int] $period, [int] $groups) {
    $open = Exchange $peer.Server 'begin' 'Opened' "$label.server.begin"
    $raw = Exchange $driver "$($peer.Route) cell $period $groups" 'Cell' "$label.client"
    $server = Exchange $peer.Server 'end' 'ServerCell' "$label.server"
    $n = $groups * $plan.BatchSize
    $elapsed = $raw.Elapsed / $peer.Ready.Frequency
    $target = $plan.BatchSize * 1e6 / $period
    if ($raw.N -ne $n -or $raw.WireReports -ne $n -or $raw.Session -ne $peer.Ready.Session -or
        $raw.Pid -ne $driver.Process.Id -or $raw.Route -ne $peer.Route -or $raw.Affinity -ne $clientMask -or $server.Affinity -ne $serverMask -or
        $open.Invocations -ne $peer.Calls -or $server.N -ne $n -or $server.CpuTicks -le 0 -or $server.Bytes -lt 0 -or
        $raw.Elapsed -le 0 -or $raw.CpuTicks -le 0 -or $raw.Bytes -le 0 -or
        $raw.PeriodUs -ne $period -or $raw.Groups -ne $groups -or $raw.Interval -le 0 -or $raw.Debt -lt 0 -or
        $raw.MinGap -lt [Math]::Floor($raw.Interval * $plan.MinSpacingFraction) -or $raw.P995Batch -le 0) {
        throw "The cell broke its workload or no-overlap invariants: $label."
    }
    $count = $last = 0L
    foreach ($bucket in $raw.Histogram) {
        if ($bucket.Ticks -le $last -or $bucket.Count -le 0) { throw "Invalid observed histogram in $label." }
        $count += $bucket.Count
        $last = $bucket.Ticks
    }
    if ($count -ne $n) { throw "Histogram and wire counts disagree in $label." }
    $peer.Calls += $n
    $valid = $raw.Overruns -le $groups * $plan.MaxOverrunFraction -and
        $raw.Debt -le $groups * $raw.Interval * $plan.MaxDebtFraction -and
        [Math]::Abs(($n / $elapsed) / $target - 1) -le $plan.RateAttainmentTolerance
    [pscustomobject]@{
        Label = $label; Raw = $raw; Server = $server; Cpu = ($raw.CpuTicks + $server.CpuTicks) / [TimeSpan]::TicksPerSecond
        ServerCpu = $server.CpuTicks / [TimeSpan]::TicksPerSecond; Elapsed = $elapsed
        Qps = $n / $elapsed; ValidPace = $valid; Overruns = $raw.Overruns; DebtUs = $raw.Debt * 1e6 / $peer.Ready.Frequency
        P995BatchUs = $raw.P995Batch * 1e6 / $peer.Ready.Frequency
    }
}

function Confirm-Drained {
    foreach ($peer in $arms.Values) {
        $done = Exchange $driver "$($peer.Route) done" 'Done' "$($peer.Label).client.done"
        if ($done.Calls -ne $peer.Calls -or !$done.SameSession -or $done.Session -ne $peer.Ready.Session -or $done.Route -ne $peer.Route) {
            throw "The original client session diverged in $($peer.Label)."
        }
    }
    foreach ($peer in $arms.Values) {
        $drain = Exchange $peer.Server 'done' 'ServerDone' "$($peer.Label).server.done"
        if ($drain.Invocations -ne $peer.Calls -or $drain.QueuedCalls -ne 0 -or $drain.ActiveCalls -ne 0) {
            throw "Physical drain diverged in $($peer.Label)."
        }
        Confirm-Exited $peer.Server
    }
    $stopped = Exchange $driver 'quit' 'ClientStopped' 'shared-client.stopped'
    if ($stopped.Routes -ne $arms.Count -or (!$Verify -and $stopped.Affinity -ne $clientMask)) {
        throw 'The client did not finish all original routes at the original affinity.'
    }
    Confirm-Exited $driver
}

function Confirm-Exited($peer) {
    if (!$peer.Process.WaitForExit(5000) -or $peer.Process.ExitCode -ne 0) { throw "Could not stop $($peer.Label) cleanly." }
}


function Aggregate-Cells([string[]] $labels) {
    $n = $clientBytes = $serverBytes = 0L
    $cpu = $serverCpu = $elapsed = 0.0
    $timeline = [Collections.Generic.SortedDictionary[long,long]]::new()
    $valid = $true
    foreach ($label in $labels) {
        $cell = $cells[$label]
        $n += $cell.Raw.N; $clientBytes += $cell.Raw.Bytes; $serverBytes += $cell.Server.Bytes
        $cpu += $cell.Cpu; $serverCpu += $cell.ServerCpu; $elapsed += $cell.Elapsed
        $valid = $valid -and $cell.ValidPace
        foreach ($bucket in $cell.Raw.Histogram) {
            [long] $key = $bucket.Ticks
            [long] $prior = 0
            $null = $timeline.TryGetValue($key, [ref] $prior)
            $timeline[$key] = $prior + $bucket.Count
        }
    }
    $target99 = [Math]::Ceiling(.99 * $n)
    $target999 = [Math]::Ceiling(.999 * $n)
    $seen = $p99 = $p999 = 0L
    foreach ($bucket in $timeline.GetEnumerator()) {
        $seen += $bucket.Value
        if ($p99 -eq 0 -and $seen -ge $target99) { $p99 = $bucket.Key }
        if ($seen -ge $target999) { $p999 = $bucket.Key; break }
    }
    if ($p99 -le 0 -or $p999 -lt $p99) { throw 'Incomplete merged histogram.' }
    [pscustomobject]@{
        Labels = $labels; N = $n; CpuSeconds = $cpu; ElapsedSeconds = $elapsed; Qps = $n / $elapsed
        CpuMicrosecondsPerRpc = $cpu * 1e6 / $n; ServerCpuMicrosecondsPerRpc = $serverCpu * 1e6 / $n
        ClientCpuMicrosecondsPerRpc = ($cpu - $serverCpu) * 1e6 / $n
        BytesPerRpc = ($clientBytes + $serverBytes) / $n; ServerBytesPerRpc = $serverBytes / $n; ClientBytesPerRpc = $clientBytes / $n
        P99Microseconds = $p99 * 1e6 / $arms.A.Ready.Frequency; P999Microseconds = $p999 * 1e6 / $arms.A.Ready.Frequency
        ValidPace = $valid; LongEnough = $cpu -ge $plan.MinimumCpuSeconds -and $elapsed -ge $plan.MinimumElapsedSeconds
    }
}

function Compare-Cells($aCell, $other, [bool] $control) {
    $qps = $other.Qps / $aCell.Qps - 1
    $cpu = $other.CpuMicrosecondsPerRpc / $aCell.CpuMicrosecondsPerRpc - 1
    $serverCpu = $other.ServerCpuMicrosecondsPerRpc / $aCell.ServerCpuMicrosecondsPerRpc - 1
    $p99 = $other.P99Microseconds / $aCell.P99Microseconds - 1
    $p999 = $other.P999Microseconds / $aCell.P999Microseconds - 1
    $alloc = $other.BytesPerRpc - $aCell.BytesPerRpc
    if ($control) {
        $budget = [Math]::Abs($qps) -le $plan.RateAndCpuBudget -and [Math]::Abs($cpu) -le $plan.RateAndCpuBudget -and
            [Math]::Abs($serverCpu) -le $plan.RateAndCpuBudget -and
            [Math]::Abs($p99) -le $plan.P99Budget -and [Math]::Abs($p999) -le $plan.P999Budget -and
            [Math]::Abs($alloc) -le $plan.StockAllocationSpread
    }
    else {
        $budget = $qps -ge -$plan.RateAndCpuBudget -and $cpu -le $plan.RateAndCpuBudget -and
            $serverCpu -le $plan.RateAndCpuBudget -and
            $p99 -le $plan.P99Budget -and $p999 -le $plan.P999Budget -and $alloc -lt 0
    }
    [pscustomobject]@{
        Stock = $aCell; Other = $other; RateChange = $qps; CpuPerRpcChange = $cpu; ServerCpuPerRpcChange = $serverCpu
        P99Change = $p99; P999Change = $p999; BytesPerRpcChange = $alloc
        ServerBytesPerRpcChange = $other.ServerBytesPerRpc - $aCell.ServerBytesPerRpc
        WithinBudget = $budget
        Qualified = $budget -and $aCell.LongEnough -and $other.LongEnough -and $aCell.ValidPace -and $other.ValidPace
    }
}

function Measure-Sequence($sequence, [int] $groups) {
    foreach ($label in $sequence.Keys) {
        $cells[$label] = Read-Cell $arms[$sequence[$label]] $label $plan.PeriodUs $groups
        $cells[$label] | Select-Object Label,Qps,Cpu,ValidPace,Overruns,DebtUs,P995BatchUs | ConvertTo-Json -Compress | Out-Host
    }
}

function Save-Qualification([string] $verdict) {
    $result.Verdict = $verdict
    $result.Windows = [ordered]@{}
    foreach ($label in $cells.Keys) {
        $result.Windows[$label] = @{ Metrics = Aggregate-Cells @($label)
            Pace = $cells[$label] | Select-Object ValidPace,Overruns,DebtUs,P995BatchUs }
    }
    $result | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath "$out/result.json"
    Write-Host $verdict
}

Build-Arm A $stockRoot
Build-Arm B $root
$arms = [ordered]@{}
$driver = $null
$cells = [ordered]@{}
$result = [ordered]@{ PeriodUs = $plan.PeriodUs; TargetQps = $plan.BatchSize * 1e6 / $plan.PeriodUs }
try {
    $arms.A = Start-Server A $stockRoot 0
    $arms.Control = Start-Server Control $stockRoot 1
    $arms.B = Start-Server B $root 2
    $driver = Start-Peer shared $stockRoot 'client' @($arms.Values | ForEach-Object { $_.ServerReady.Port })
    foreach ($arm in $arms.Values) { Confirm-Warm $arm }
    if (@($arms.Values.Ready.Session | Sort-Object -Unique).Count -ne $arms.Count -or
        @($arms.Values.ServerReady.Pid | Sort-Object -Unique).Count -ne $arms.Count) {
        throw 'The warm server processes and physical sessions must be distinct.'
    }

    if ($Verify) {
        $proof = [ordered]@{}
        foreach ($round in 1..2) {
            foreach ($arm in $arms.Values) {
                $label = "$($arm.Label)-$round"
                $opened = Exchange $arm.Server 'begin' 'Opened' "$label.proof.begin"
                $clientProof = Exchange $driver "$($arm.Route) proof" 'Proof' "$label.proof.client"
                $serverProof = Exchange $arm.Server 'end' 'ServerCell' "$label.proof.server"
                if ($opened.Invocations -ne $arm.Calls -or $clientProof.Session -ne $arm.Ready.Session -or
                    $clientProof.Pid -ne $driver.Process.Id -or $clientProof.Route -ne $arm.Route -or $clientProof.N -ne 64 -or
                    $clientProof.WireReports -ne 64 -or $serverProof.N -ne 64 -or $serverProof.CpuTicks -ne 0 -or $serverProof.Bytes -ne 0) {
                    throw "Wrong functional admitted-peer witness: $label"
                }
                $arm.Calls += 64
                $proof[$label] = @{ ClientPid = $arm.Ready.Pid; ServerPid = $arm.ServerReady.Pid; Calls = $arm.Calls;
                    Session = $arm.Ready.Session; WireReportsInCell = 64 }
            }
        }
        Confirm-Drained
        [ordered]@{ Scope = 'Functional admitted warm TCP only'; OriginalSessionsDrained = $true;
            ClientPid = $driver.Process.Id; Arms = $proof } |
            ConvertTo-Json -Depth 5 | Tee-Object -FilePath "$out/smoke.json"
        return
    }

    $cal = Read-Cell $arms.A 'cal-7500' $plan.PeriodUs $plan.CalibrationGroups
    $groups = [int][Math]::Max($plan.MinimumGroups, $plan.GroupQuantum *
        [Math]::Ceiling(($plan.PlannedCpuSecondsPerWindow / $cal.Cpu) * $plan.CalibrationGroups / $plan.GroupQuantum))
    $cal | Select-Object Label,Elapsed,Qps,P995BatchUs,ValidPace,DebtUs,Overruns,
        @{N='ServerGcCollections';E={$_.Server.GcCollections}},@{N='CombinedCpuSeconds';E={$_.Cpu}},
        @{N='MaximumBatchUs';E={$_.Raw.MaximumBatch * 1e6 / $arms.A.Ready.Frequency}},
        @{N='MaximumWakeLagUs';E={$_.Raw.MaximumLag * 1e6 / $arms.A.Ready.Frequency}} |
        ConvertTo-Json | Set-Content -LiteralPath "$out/calibration.json"
    $result.Groups = $groups
    if (!$cal.ValidPace -or $cal.P995BatchUs -gt $plan.PeriodUs * $plan.MaxBatchP995DuringCalibration -or $groups -gt $plan.MaximumGroups) {
        Confirm-Drained
        Save-Qualification 'STOCK_CALIBRATION_NOT_QUALIFIED'
        return
    }

    Measure-Sequence $plan.Opening $groups
    $opening = Aggregate-Cells @('AA-A0','AA-A1')
    $result.OpeningAA = Compare-Cells $opening (Aggregate-Cells @('AA-C0','AA-C1')) $true
    if (!$result.OpeningAA.Qualified) {
        Confirm-Drained
        Save-Qualification 'OPENING_AA_NOT_QUALIFIED'
        return
    }

    Measure-Sequence $plan.Paired $groups
    Confirm-Drained
    $forward = Aggregate-Cells @('AB-A0','AB-A1')
    $reverse = Aggregate-Cells @('BA-A0','BA-A1')
    $result.OpeningVsClosing = Compare-Cells $opening $reverse $true
    $result.AdjacentStock = Compare-Cells $forward $reverse $true
    $result.ABBA = Compare-Cells $forward (Aggregate-Cells @('AB-B0','AB-B1')) $false
    $result.BAAB = Compare-Cells $reverse (Aggregate-Cells @('BA-B0','BA-B1')) $false
    $verdict = if (!$result.OpeningVsClosing.Qualified -or !$result.AdjacentStock.Qualified) { 'CLOSING_AA_NOT_QUALIFIED' }
        elseif (!$result.ABBA.Qualified -or !$result.BAAB.Qualified) { 'AB_OR_BA_NOT_QUALIFIED' }
        else { 'PAIRED_HOSTED_PASS' }
    Save-Qualification $verdict
}
catch {
    $_ | Out-String | Set-Content -LiteralPath "$out/failure.txt"
    throw
}
finally {
    try { Close-Peer $driver }
    finally { foreach ($arm in $arms.Values) { Close-Peer $arm.Server } }
}
