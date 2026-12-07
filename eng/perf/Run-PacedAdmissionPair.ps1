param(
    [Parameter(Mandatory)][string] $Stock,
    [Parameter(Mandatory)][string] $Product,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $AffinityFile,
    [ValidateSet('admitted','partitioned')][string] $Profile = 'admitted',
    [switch] $Verify,
    [string] $LocalStockCheckout
)

$ErrorActionPreference = 'Stop'
if (!$Verify -and (!$IsLinux -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
    throw 'Formal measurement requires a GitHub-hosted Linux runner.'
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$out = [IO.Path]::GetFullPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $out -Force
if ($Profile -ne 'admitted' -or $Verify) { throw 'This affinity run is the admitted phase only.' }
$partitioned = $false
$copyOld = $false
$topology = Get-Content -Raw -LiteralPath $AffinityFile | ConvertFrom-Json
if (!$topology.Eligible -or $topology.ServerCpus.Count -lt 1 -or $topology.ClientCpus.Count -lt 1) {
    throw 'No separately proven Linux cores for the peers.'
}
$controlFixture = 'test/SharpLink.AdmissionContextProof'
$source = 'test/SharpLink.PacedAdmissionProof'
$plan = [ordered]@{
    Stock = $Stock; Product = $Product; Fixture = $env:GITHUB_SHA
    Scope = 'real named TCP c8; no-queue plain Unary; independently observed client and server processes'
    Profile = $Profile; Computer = [Environment]::MachineName; OS = [Environment]::OSVersion.VersionString
    Topology = $topology
    Runtime = '10.0.15'; Concurrency = 8; BatchSize = 64; Warm = 8192
    CalibrationPeriodsUs = @(5000); CalibrationGroups = 640; FrozenGroups = 2304
    MaxBatchP995DuringCalibration = 0.85; MaxOverrunFraction = 0.005; MaxDebtFraction = 0.01
    MinSpacingFraction = 0.90; RateAttainmentTolerance = 0.01
    MinimumCpuSeconds = 9; MinimumElapsedSeconds = 3
    RateAndCpuBudget = 0.03; P99Budget = 0.05; P999Budget = 0.10; StockAllocationSpread = 12
    StockPreflight = @('Q0','Q1','Q2','Q3')
    Order = if ($partitioned) { @('A0','B0','B1','A1') } else { @('A0','B0','B1','A1','B2','A2','A3','B3') }
}
$plan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$out/plan.json"
$env:DOTNET_TieredCompilation = '0'
dotnet --info | Set-Content -LiteralPath "$out/dotnet-info.txt"
if ($LASTEXITCODE) { throw "dotnet info exited $LASTEXITCODE" }

git -C $root diff --exit-code $Product HEAD -- src test/SharpLink.IntegrationTests test/SharpLink.UnitTests
if ($LASTEXITCODE) { throw 'Validation branch differs from the exact product.' }
if ($Verify) {
    $stockRoot = (Resolve-Path -LiteralPath $LocalStockCheckout).Path
    if ((git -C $stockRoot rev-parse HEAD) -ne $Stock) { throw 'Functional stock checkout differs from exact stock.' }
}
else {
    $archive = Join-Path $env:RUNNER_TEMP "paced-$Profile-stock.zip"
    git -C $root archive --format=zip --output=$archive $Stock
    if ($LASTEXITCODE) { throw 'Could not archive exact stock source.' }
    $stockRoot = Join-Path $env:RUNNER_TEMP "paced-$Profile-stock"
    Expand-Archive -LiteralPath $archive -DestinationPath $stockRoot
}
$null = New-Item -ItemType Directory -Path "$stockRoot/$source"
foreach ($file in @('PacedAdmissionProof.csproj','BatchClock.cs','Peer.cs','Program.cs')) {
    Copy-Item -LiteralPath "$root/$source/$file" -Destination "$stockRoot/$source/$file"
}
if ($copyOld) {
    $null = New-Item -ItemType Directory -Path "$stockRoot/$controlFixture"
    foreach ($file in @('AdmissionContextProof.csproj','Peer.cs','Program.cs')) {
        Copy-Item -LiteralPath "$root/$controlFixture/$file" -Destination "$stockRoot/$controlFixture/$file"
    }
}

function Build-Arm([string] $label, [string] $checkout) {
    Push-Location -LiteralPath $checkout
    try {
        dotnet build "$source/PacedAdmissionProof.csproj" -c Release --nologo |
            Tee-Object -FilePath "$out/build-$label.txt" | Out-Host
        if ($LASTEXITCODE) { throw "Build of $label exited $LASTEXITCODE" }
        if ($copyOld) {
            dotnet build "$controlFixture/AdmissionContextProof.csproj" -c Release --nologo |
                Tee-Object -FilePath "$out/build-$label-denied.txt" | Out-Host
            if ($LASTEXITCODE) { throw "Functional rejection build of $label exited $LASTEXITCODE" }
            $denial = dotnet exec --fx-version $plan.Runtime "$checkout/$controlFixture/bin/Release/net10.0/SharpLink.Benchmarks.dll" denied
            if ($LASTEXITCODE) { throw "Functional rejection proof of $label exited $LASTEXITCODE" }
            $denial | Set-Content -LiteralPath "$out/$label.denied-proof.json"
            $d = $denial | ConvertFrom-Json
            if ($d.Calls -ne 8192 -or $d.WireReports -ne 8192 -or $d.MeasuredServiceCalls -ne 0 -or !$d.Recovered -or $d.Mode -ne 'denied') {
                throw "The named TCP configured rejection outcome diverged in $label."
            }
        }
    }
    finally { Pop-Location }
}



function Expand-CpuMask([string] $list) {
    $cpus = foreach ($range in $list.Trim().Split(',')) {
        if ($range -match '^(\d+)-(\d+)$') { ([int]$Matches[1])..([int]$Matches[2]) }
        elseif ($range -match '^\d+$') { [int]$range }
        else { throw "Invalid or missing cpuset: $list" }
    }
    ($cpus | Sort-Object -Unique) -join ','
}

function Assert-PeerAffinity($peer, [string] $role) {
    $expect = if ($role -eq 'server') { $topology.ServerCpus -join ',' } else { $topology.ClientCpus -join ',' }
    $seen = [IO.File]::ReadLines("/proc/$($peer.Process.Id)/status") |
        Where-Object { $_ -match '^Cpus_allowed_list:' } | Select-Object -First 1
    if (!$seen) { throw "Missing Linux cpuset for $($peer.Label)." }
    $actual = Expand-CpuMask ($seen.Split(':', 2)[1])
    if ($actual -ne $expect) { throw "Affinity mismatch on $($peer.Label): $actual vs $expect." }
    $actual
}

function Read-HostScheduling {
    $steal = [ordered]@{}
    $switches = -1L
    $selected = @($topology.ServerCpus) + @($topology.ClientCpus)
    foreach ($line in [IO.File]::ReadLines('/proc/stat')) {
        if ($line -match '^cpu(\d+)\s') {
            $key = $Matches[1]
            if ([int]$key -in $selected) {
                $col = $line.Trim() -split '\s+'
                if ($col.Count -le 8) { throw "No steal counter for Linux CPU $key." }
                $steal[$key] = [long]$col[8]
            }
        }
        if ($line -match '^ctxt\s+(\d+)') { $switches = [long]$Matches[1] }
    }
    if ($steal.Count -ne ($topology.ServerCpus.Count + $topology.ClientCpus.Count) -or $switches -lt 0) {
        throw 'Incomplete /proc/stat scheduling snapshot.'
    }
    @{ StealTicks = $steal; HostSwitches = $switches }
}

function Read-PeerScheduling($peer, [string] $role) {
    $mask = Assert-PeerAffinity $peer $role
    $threads = @{}
    $vanished = 0
    foreach ($directory in [IO.Directory]::EnumerateDirectories("/proc/$($peer.Process.Id)/task")) {
        try {
            $name = [IO.Path]::GetFileName($directory)
            $state = [IO.File]::ReadAllText("$directory/status")
            $vol = [regex]::Match($state, '(?m)^voluntary_ctxt_switches:\s+(\d+)')
            $invol = [regex]::Match($state, '(?m)^nonvoluntary_ctxt_switches:\s+(\d+)')
            $sched = [IO.File]::ReadAllText("$directory/schedstat").Trim() -split '\s+'
            if (!$vol.Success -or !$invol.Success -or $sched.Count -lt 3) { throw "Missing Linux thread counts." }
            $threads[$name] = @{ Voluntary = [long]$vol.Groups[1].Value; Involuntary = [long]$invol.Groups[1].Value
                RunqueueNs = [long]$sched[1]; Scheduled = [long]$sched[2] }
        }
        catch { $vanished++ }
    }
    if ($threads.Count -eq 0) { throw "No /proc task counters from $($peer.Label)." }
    @{ Allowed = $mask; Threads = $threads; UnreadableOrVanished = $vanished }
}

function Read-Scheduling($arm) {
    @{ Host = Read-HostScheduling; Client = Read-PeerScheduling $arm.Client 'client'
        Server = Read-PeerScheduling $arm.Server 'server' }
}

function Compare-ThreadScheduling($before, $after) {
    $counts = [ordered]@{ Voluntary = 0L; Involuntary = 0L; RunqueueNs = 0L; Scheduled = 0L }
    $lost = $new = $retained = $reset = 0
    foreach ($threadId in $before.Threads.Keys) {
        if (!$after.Threads.ContainsKey($threadId)) { $lost++; continue }
        $a = $before.Threads[$threadId]
        $b = $after.Threads[$threadId]
        if ($b.Voluntary -lt $a.Voluntary -or $b.Involuntary -lt $a.Involuntary -or
            $b.RunqueueNs -lt $a.RunqueueNs -or $b.Scheduled -lt $a.Scheduled) { $reset++; continue }
        $retained++
        foreach ($key in @('Voluntary','Involuntary','RunqueueNs','Scheduled')) {
            $counts[$key] += $b[$key] - $a[$key]
        }
    }
    foreach ($threadId in $after.Threads.Keys) {
        if (!$before.Threads.ContainsKey($threadId)) { $new++ }
    }
    [ordered]@{ CountsFromMatchedThreads = $counts; MatchedThreads = $retained; NewThreads = $new
        LostThreads = $lost; ResetThreads = $reset; UnreadableBefore = $before.UnreadableOrVanished
        UnreadableAfter = $after.UnreadableOrVanished; Affinity = $after.Allowed }
}

function Compare-Scheduling($before, $after) {
    $steal = [ordered]@{}
    foreach ($core in $after.Host.StealTicks.Keys) {
        $steal[$core] = $after.Host.StealTicks[$core] - $before.Host.StealTicks[$core]
    }
    [ordered]@{ CpuStealTicksBySelectedCpu = $steal; HostContextSwitches = $after.Host.HostSwitches - $before.Host.HostSwitches
        Server = Compare-ThreadScheduling $before.Server $after.Server
        Client = Compare-ThreadScheduling $before.Client $after.Client }
}

function Start-Peer([string] $label, [string] $checkout, [string] $role, [int] $port = 0) {
    $options = [Diagnostics.ProcessStartInfo]::new()
    $options.FileName = (Get-Command taskset -CommandType Application | Select-Object -First 1).Source
    $dotnetLauncher = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    $cpus = if ($role -eq 'server') { $topology.ServerCpus -join ',' } else { $topology.ClientCpus -join ',' }
    foreach ($argument in @('--cpu-list',$cpus,$dotnetLauncher)) { $options.ArgumentList.Add($argument) }
    $options.UseShellExecute = $false
    $options.CreateNoWindow = $true
    $options.RedirectStandardInput = $options.RedirectStandardOutput = $options.RedirectStandardError = $true
    $mode = if ($Verify) { '--verify' } else { '--hosted' }
    foreach ($argument in @('exec','--fx-version',$plan.Runtime,
        "$checkout/$source/bin/Release/net10.0/SharpLink.Benchmarks.dll",$role,$mode,$Profile)) {
        $options.ArgumentList.Add($argument)
    }
    if ($port) { $options.ArgumentList.Add([string]$port) }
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

function Close-Arm($arm) {
    if ($null -ne $arm) {
        try { Close-Peer $arm.Client } finally { Close-Peer $arm.Server }
    }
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

function Start-Arm([string] $label, [string] $checkout) {
    $server = $client = $null
    try {
        $server = Start-Peer $label $checkout 'server'
        $serverReady = Exchange $server '' 'ServerReady' "$label.server.ready"
        if ($serverReady.Pid -ne $server.Process.Id -or $serverReady.Runtime -ne $plan.Runtime -or $serverReady.Port -le 0) {
            throw "Invalid $label server identity."
        }
        $client = Start-Peer $label $checkout 'client' $serverReady.Port
        $ready = Exchange $client '' 'Ready' "$label.client.ready"
        $warm = Exchange $server 'warm' 'ServerWarm' "$label.server.warm"
        $expectedWarm = if ($Verify) { 16 } else { $plan.Warm }
        if ($ready.Pid -ne $client.Process.Id -or $ready.Pid -eq $serverReady.Pid -or $ready.Runtime -ne $plan.Runtime -or
            $ready.Path -ne $Profile -or !$ready.Session -or $ready.Frequency -le 0 -or $ready.ProcessorCount -le 0 -or
            $ready.Frequency -ne $serverReady.Frequency -or $ready.ProcessorCount -ne $serverReady.ProcessorCount -or
            $ready.Warm -ne $expectedWarm -or $ready.BatchSize -ne $plan.BatchSize -or $ready.Concurrency -ne $plan.Concurrency -or
            $warm.Invocations -ne $expectedWarm -or $warm.Deadline -or !$warm.PrivateToken -or !$warm.SelectorValid -or
            $warm.SelectorCalls -ne $(if ($partitioned) { $expectedWarm } else { 0 })) {
            throw "Invalid $label peer profile or admitted/no-token witness."
        }
        [ordered]@{
            Server = Assert-PeerAffinity $server 'server'; Client = Assert-PeerAffinity $client 'client'
            ServerPid = $server.Process.Id; ClientPid = $client.Process.Id
        } | ConvertTo-Json | Set-Content -LiteralPath "$out/$label.affinity.json"
        [pscustomobject]@{ Label = $label; Client = $client; Server = $server; Ready = $ready; ServerReady = $serverReady; Calls = $expectedWarm }
    }
    catch {
        try { Close-Peer $client } finally { Close-Peer $server }
        throw
    }
}

function Read-Cell($peer, [string] $label, [int] $period, [int] $groups) {
    $beforeScheduling = Read-Scheduling $peer
    $open = Exchange $peer.Server 'begin' 'Opened' "$label.server.begin"
    $raw = Exchange $peer.Client "cell $period $groups" 'Cell' "$label.client"
    $server = Exchange $peer.Server 'end' 'ServerCell' "$label.server"
    $afterScheduling = Read-Scheduling $peer
    $scheduling = Compare-Scheduling $beforeScheduling $afterScheduling
    $coveredGroups = ($raw.TailBursts | Measure-Object Groups -Sum).Sum
    if ($coveredGroups -ne $groups) { throw "Missing chronological tail buckets in $label." }
    [ordered]@{ Scope = 'Approximate window envelope incl. peer acknowledgements; no in-window polling.'
        Before = $beforeScheduling; After = $afterScheduling; Delta = $scheduling
        Frequency = $peer.Ready.Frequency; TailBursts = $raw.TailBursts } |
        ConvertTo-Json -Depth 12 | Set-Content -LiteralPath "$out/$label.scheduler.json"
    $n = $groups * $plan.BatchSize
    $elapsed = $raw.Elapsed / $peer.Ready.Frequency
    $target = $plan.BatchSize * 1e6 / $period
    if ($raw.N -ne $n -or $raw.WireReports -ne $n -or $raw.Session -ne $peer.Ready.Session -or
        $open.Invocations -ne $peer.Calls -or $server.N -ne $n -or $server.CpuTicks -le 0 -or $server.Bytes -lt 0 -or
        $open.SelectorCalls -ne $(if ($partitioned) { $peer.Calls } else { 0 }) -or !$server.SelectorValid -or
        $server.SelectorCalls -ne $(if ($partitioned) { $n } else { 0 }) -or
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

function Read-Done($peer) {
    $done = Exchange $peer.Client 'done' 'Done' "$($peer.Label).client.done"
    $drain = Exchange $peer.Server 'done' 'ServerDone' "$($peer.Label).server.done"
    if ($done.Calls -ne $peer.Calls -or !$done.SameSession -or $done.Session -ne $peer.Ready.Session -or
        $drain.Invocations -ne $peer.Calls -or $drain.QueuedCalls -ne 0 -or $drain.ActiveCalls -ne 0 -or
        !$drain.SelectorValid -or $drain.SelectorCalls -ne $(if ($partitioned) { $peer.Calls } else { 0 })) {
        throw "The original session or physical drain diverged in $($peer.Label)."
    }
    foreach ($p in @($peer.Client,$peer.Server)) {
        if (!$p.Process.WaitForExit(5000) -or $p.Process.ExitCode -ne 0) { throw "Could not stop $($p.Label) cleanly." }
    }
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
        P99Microseconds = $p99 * 1e6 / $A.Ready.Frequency; P999Microseconds = $p999 * 1e6 / $A.Ready.Frequency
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
            $p99 -le $plan.P99Budget -and $p999 -le $plan.P999Budget -and
            $(if ($partitioned) { [Math]::Abs($alloc) -le $plan.StockAllocationSpread } else { $alloc -lt 0 })
    }
    [pscustomobject]@{
        Stock = $aCell; Other = $other; RateChange = $qps; CpuPerRpcChange = $cpu; ServerCpuPerRpcChange = $serverCpu
        P99Change = $p99; P999Change = $p999; BytesPerRpcChange = $alloc
        ServerBytesPerRpcChange = $other.ServerBytesPerRpc - $aCell.ServerBytesPerRpc
        WithinBudget = $budget
        Qualified = $budget -and $aCell.LongEnough -and $other.LongEnough -and $aCell.ValidPace -and $other.ValidPace
    }
}

Build-Arm A $stockRoot
Build-Arm B $root
$A = $B = $null
try {
    $A = Start-Arm A $stockRoot
    if ($Verify) {
        $B = Start-Arm B $root
        $proof = [ordered]@{}
        foreach ($arm in @($A,$B)) {
            $label = $arm.Label
            $before = Exchange $arm.Server 'begin' 'Opened' "$label.proof.begin"
            $clientProof = Exchange $arm.Client 'proof' 'Proof' "$label.proof.client"
            $serverProof = Exchange $arm.Server 'end' 'ServerCell' "$label.proof.server"
            if ($before.Invocations -ne $arm.Calls -or $clientProof.Session -ne $arm.Ready.Session -or
                $clientProof.N -ne 64 -or $clientProof.WireReports -ne 64 -or $serverProof.N -ne 64 -or
                $serverProof.CpuTicks -ne 0 -or $serverProof.Bytes -ne 0) {
                throw "Wrong functional admitted-peer witness: $label"
            }
            $arm.Calls += 64
            Read-Done $arm
            $proof[$label] = @{ ClientPid = $arm.Ready.Pid; ServerPid = $arm.ServerReady.Pid; Calls = $arm.Calls;
                Session = $arm.Ready.Session; WireReportsInCell = 64; OriginalSessionDrained = $true }
        }
        [ordered]@{ Scope = 'Functional admitted warm TCP only'; Arms = $proof } |
            ConvertTo-Json -Depth 5 | Tee-Object -FilePath "$out/smoke.json"
        return
    }

    $calibration = [ordered]@{}
    $period = 0
    $groups = 0
    foreach ($attempt in $plan.CalibrationPeriodsUs) {
        $cal = Read-Cell $A "cal-$attempt" $attempt $plan.CalibrationGroups
        $calibration["$attempt"] = $cal | Select-Object Label,Elapsed,Qps,P995BatchUs,ValidPace,DebtUs,Overruns,
            @{N='ServerGcCollections';E={$_.Server.GcCollections}},@{N='CombinedCpuSeconds';E={$_.Cpu}},
            @{N='MaximumBatchUs';E={$_.Raw.MaximumBatch * 1e6 / $A.Ready.Frequency}},
            @{N='MaximumWakeLagUs';E={$_.Raw.MaximumLag * 1e6 / $A.Ready.Frequency}}
        if ($cal.ValidPace -and $cal.P995BatchUs -le $attempt * $plan.MaxBatchP995DuringCalibration) {
            $groups = $plan.FrozenGroups
            $period = $attempt
            break
        }
    }
    $calibration | ConvertTo-Json | Set-Content -LiteralPath "$out/calibration.json"
    if (!$period) {
        Read-Done $A
        @{ Profile = $Profile; Verdict = 'Stock calibration not qualified' } |
            ConvertTo-Json | Set-Content -LiteralPath "$out/result.json"
        'Stock calibration not qualified'
        return
    }
    $cells = [ordered]@{}
    foreach ($label in $plan.StockPreflight) {
        $cells[$label] = Read-Cell $A $label $period $groups
        $cells[$label] | Select-Object Label,Qps,Cpu,ValidPace,Overruns,DebtUs,P995BatchUs | ConvertTo-Json -Compress | Out-Host
    }
    $preflight = Compare-Cells (Aggregate-Cells @('Q0','Q1')) (Aggregate-Cells @('Q2','Q3')) $true
    if (!$preflight.Qualified) {
        Read-Done $A
        [ordered]@{ Profile = $Profile; Verdict = 'A/A not qualified'; PeriodUs = $period; Groups = $groups
            StockPreflight = $preflight; CandidateMeasured = $false } |
            ConvertTo-Json -Depth 12 | Set-Content -LiteralPath "$out/result.json"
        'A/A not qualified; candidate did not run.'
        return
    }

    $B = Start-Arm B $root
    if ($A.Ready.Frequency -ne $B.Ready.Frequency -or $A.Ready.ProcessorCount -ne $B.Ready.ProcessorCount -or
        $A.Ready.ServerGC -ne $B.Ready.ServerGC -or $A.ServerReady.ServerGC -ne $B.ServerReady.ServerGC -or
        $A.Ready.Session -eq $B.Ready.Session) {
        throw 'Peer configurations differ or were not isolated.'
    }
    foreach ($label in $plan.Order) {
        $peer = if ($label.StartsWith('A')) { $A } else { $B }
        $cells[$label] = Read-Cell $peer $label $period $groups
        $cells[$label] | Select-Object Label,Qps,Cpu,ValidPace,Overruns,DebtUs,P995BatchUs | ConvertTo-Json -Compress | Out-Host
    }
    Read-Done $A
    Read-Done $B
    if ($partitioned) {
        $edges = Compare-Cells (Aggregate-Cells @('Q2','Q3')) (Aggregate-Cells @('A0','A1')) $true
        $ab = Compare-Cells (Aggregate-Cells @('A0','A1')) (Aggregate-Cells @('B0','B1')) $false
        $ba = $null # This shorter adverse control is one bracketed ABBA, not two independent directions.
    }
    else {
        $edges = Compare-Cells (Aggregate-Cells @('A0','A1')) (Aggregate-Cells @('A2','A3')) $true
        $ab = Compare-Cells (Aggregate-Cells @('A0','A1')) (Aggregate-Cells @('B0','B1')) $false
        $ba = Compare-Cells (Aggregate-Cells @('A2','A3')) (Aggregate-Cells @('B2','B3')) $false
    }
    $qualifiedPace = $ab.Stock.LongEnough -and $ab.Other.LongEnough -and $ab.Other.ValidPace -and
        ($partitioned -or ($ba.Stock.LongEnough -and $ba.Other.LongEnough -and $ba.Other.ValidPace))
    $verdict = if (!$edges.Qualified) { 'A/A not qualified' }
        elseif (!$qualifiedPace) { 'Paired exposure or pace not qualified' }
        elseif (!$ab.Qualified -or (!$partitioned -and !$ba.Qualified)) { 'Paired performance outside budget' }
        else { 'Paced comparison within budget' }
    $details = [ordered]@{}
    foreach ($label in @($plan.StockPreflight) + @($plan.Order)) {
        $details[$label] = @{ Metrics = Aggregate-Cells @($label)
            Pace = $cells[$label] | Select-Object ValidPace,Overruns,DebtUs,P995BatchUs }
    }
    [ordered]@{
        Profile = $Profile; Verdict = $verdict; PeriodUs = $period; Groups = $groups; TargetQps = $plan.BatchSize * 1e6 / $period
        StockPreflight = $preflight; InterleavedStock = $edges; ABBA = $ab; BAAB = $ba; Windows = $details
    } | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath "$out/result.json"
    $verdict
}
catch {
    $_ | Out-String | Set-Content -LiteralPath "$out/failure.txt"
    throw
}
finally {
    try { Close-Arm $B } finally { Close-Arm $A }
}
