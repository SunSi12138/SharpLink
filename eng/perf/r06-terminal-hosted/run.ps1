[CmdletBinding()]
param([switch] $Smoke, [string] $ResultDirectory)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or (!$Smoke -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'))) {
    throw 'Formal sampling is restricted to GitHub-hosted Windows. Use -Smoke for functional verification.'
}
$base = 'b19d6e964542f48fd9b82a814b31d8b59d85ebb8'
$head = 'fafe7e69e1711dc3a581a4b74648033f2fac8f44'
$combinedTree = '9da6c7f7591adbc31a3c7970906007427385f0d6'
$checkout = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or (!$Smoke -and $checkout -cne $env:GITHUB_SHA)) { throw 'Wrong fixture checkout.' }
$candidate = git rev-parse 'HEAD^'
if ($LASTEXITCODE -ne 0 -or (git rev-parse "$candidate^1") -cne $base -or
    (git rev-parse "$candidate^2") -cne $head -or (git rev-parse "$candidate^{tree}") -cne $combinedTree) {
    throw 'Expected the frozen dev and original product PR as exact parents of the candidate integration tree.'
}
$fixture = 'test/SharpLink.R06TerminalHosted'
$files = @('.github/workflows/r06-terminal-hosted.yml', 'eng/perf/r06-terminal-hosted/run.ps1',
    "$fixture/Program.cs", "$fixture/R06TerminalHosted.csproj")
$changed = @(git diff --name-only $candidate $checkout)
if ($LASTEXITCODE -ne 0 -or (Compare-Object $changed $files -CaseSensitive)) { throw 'The fixture changed product files.' }
git diff --exit-code $checkout -- $files
if ($LASTEXITCODE -ne 0) { throw 'The fixture has uncommitted changes.' }

if (!$ResultDirectory) {
    if ($Smoke) { throw '-Smoke requires a new, explicitly named result directory.' }
    $ResultDirectory = Join-Path $env:RUNNER_TEMP 'r06-terminal-receipts'
}
$root = (Get-Location).Path
$results = [IO.Path]::GetFullPath($ResultDirectory, $root)
if (Test-Path -LiteralPath $results) { throw "Result directory already exists: $results" }
$baseline = "$results-stock-src"
$archive = "$results-stock.tar"
if ((Test-Path -LiteralPath $baseline) -or (Test-Path -LiteralPath $archive)) { throw 'The stock export already exists.' }
foreach ($folder in @($results, $baseline)) { [void][IO.Directory]::CreateDirectory($folder) }
$env:DOTNET_TieredCompilation = '0'
$available = [Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity.ToInt64()
$mask = 0L
if (!$Smoke) {
    # Prefer to leave logical CPU zero to the OS while both processes take turns on one CPU.
    $usable = $available -band (-bnot 1L)
    if ($usable -eq 0) { $usable = $available }
    $mask = $usable -band (-$usable)
    if ($mask -le 0) { throw 'No usable hosted CPU affinity.' }
}
$summary = [ordered]@{
    Scope = 'c1, real prepared named TCP, client and server in each persistent peer, built-in Retry, no Activity listener';
    Mode = if ($Smoke) { 'FUNCTIONAL_ONLY' } else { 'GITHUB_HOSTED_WINDOWS' };
    A = $base; B = $candidate; PullRequestHead = $head; BTree = $combinedTree; Fixture = $checkout;
    Environment = $env:RUNNER_ENVIRONMENT; Image = $env:ImageVersion; SDK = (dotnet --version);
    AffinityAvailable = $available; AffinityRequested = $mask; Tiering = $env:DOTNET_TieredCompilation;
    WindowPlan = if (!$Smoke) {
        [ordered]@{ Warm = 32768; Raw = 3; RawPerWindow = 327680; LatencyBlocks = 3; LatencyPerBlock = 131072;
            MinWallSeconds = 3; MinCpuSecondsPerCell = 9 }
    };
    Peers = [ordered]@{}; Cells = [ordered]@{}; Gates = [ordered]@{}; Status = 'START'; Error = $null
}
$peers = [System.Collections.Generic.List[object]]::new()

function Save-Result {
    ConvertTo-Json -InputObject $summary -Depth 12 | Set-Content -LiteralPath (Join-Path $results 'summary.json') -Encoding utf8
}

function Build($arm, $folder) {
    dotnet build (Join-Path $folder "$fixture/R06TerminalHosted.csproj") -c Release -m:3 --disable-build-servers --nologo 2>&1 |
        Tee-Object -FilePath (Join-Path $results "build-$arm.log") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build failed in $arm" }
}

function Read-Peer($peer, $timeout) {
    $line = $peer.Process.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds($timeout)).GetAwaiter().GetResult()
    if (!$line) { throw "$($peer.Id) closed stdout before a reply." }
    ConvertFrom-Json -InputObject $line
}

function Start-Peer($id, $folder) {
    $p = [Diagnostics.Process]::new()
    $p.StartInfo.FileName = (Get-Command dotnet -CommandType Application).Source
    $p.StartInfo.WorkingDirectory = $folder
    $p.StartInfo.UseShellExecute = $false
    $p.StartInfo.CreateNoWindow = $true
    $p.StartInfo.RedirectStandardInput = $true
    $p.StartInfo.RedirectStandardOutput = $true
    $p.StartInfo.RedirectStandardError = $true
    $p.StartInfo.ArgumentList.Add((Join-Path $folder "$fixture/bin/Release/net10.0/SharpLink.Benchmarks.dll"))
    if ($Smoke) {
        $p.StartInfo.ArgumentList.Add('--smoke')
    } else {
        $p.StartInfo.ArgumentList.Add('--peer')
        $p.StartInfo.ArgumentList.Add($mask.ToString('x'))
    }
    if (!$p.Start()) { throw "Could not start $id." }
    $peer = [ordered]@{ Id = $id; Process = $p; ErrorRead = $p.StandardError.ReadToEndAsync();
        Ready = $null; Terminals = 0; Count = 0; Closed = $false }
    $peers.Add($peer)
    $r = Read-Peer $peer 60
    $warm = if ($Smoke) { 64 } else { $summary.WindowPlan.Warm }
    if ($r.Phase -cne 'ready' -or $r.Pid -ne $p.Id -or !$r.PhysicalSession -or
        [guid]$r.PhysicalSession -eq [guid]::Empty -or $r.Warm -ne $warm -or $r.Frequency -le 0 -or
        $r.Runtime -notlike '.NET 10.*' -or (!$Smoke -and ($r.Affinity -ne $mask -or ($r.AllowedAffinity -band $mask) -ne $mask))) {
        throw "$id failed the peer session, affinity, warmup or runtime check."
    }
    $peer.Ready = $r
    $peer.Terminals = $warm
    $summary.Peers[$id] = $r
    Save-Result
    $peer
}

function Stop-Peer($peer) {
    if ($peer.Closed) { return }
    $p = $peer.Process
    try {
        if (!$p.HasExited) {
            $p.StandardInput.WriteLine('quit')
            $p.StandardInput.Close()
            if (!$p.WaitForExit(15000)) {
                throw "$($peer.Id) did not exit after quit."
            }
        }
        if ($p.ExitCode -ne 0) { throw "$($peer.Id) exited $($p.ExitCode)." }
    } finally {
        if (!$p.HasExited) { $p.Kill(); [void]$p.WaitForExit(5000) }
        $peer.Closed = $true
        $p.Dispose()
        $stderr = $peer.ErrorRead.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        Set-Content -LiteralPath (Join-Path $results "$($peer.Id).stderr.log") -Value $stderr -Encoding utf8
    }
}

function Run-Cell($name, $peer) {
    $plan = $summary.WindowPlan
    $command = if ($Smoke) { 'verify' } else { 'measure' }
    $newTerminals = if ($Smoke) { 64 } else { $plan.Raw * $plan.RawPerWindow + $plan.LatencyBlocks * $plan.LatencyPerBlock }
    $peer.Process.StandardInput.WriteLine($command)
    $peer.Process.StandardInput.Flush()
    $r = Read-Peer $peer 150
    ConvertTo-Json -InputObject $r -Depth 8 | Set-Content -LiteralPath (Join-Path $results "$name.raw.json") -Encoding utf8
    $total = $peer.Terminals + $newTerminals
    if ($r.Phase -cne 'cell' -or !$r.OwnerUnchangedAndDrained -or $r.PhysicalSession -cne $peer.Ready.PhysicalSession -or
        $r.Ordinal -ne ($peer.Count + 1) -or $r.StartTerminals -ne $peer.Terminals -or $r.Totals.Terminals -ne $total -or
        $r.Totals.Acquired -ne 2 * $total -or $r.Totals.Reported -ne 0 -or $r.Totals.ServerCalls -ne 0) {
        throw "$name had invalid scope, persistent session or terminal counts."
    }
    $peer.Terminals = $total
    $peer.Count++
    if ($Smoke) {
        $summary.Cells[$name] = [ordered]@{ Peer = $peer.Id; NewTerminals = $newTerminals;
            PhysicalSession = $r.PhysicalSession; Totals = $r.Totals; OwnerUnchangedAndDrained = $true }
        Save-Result
        return
    }
    $f = $peer.Ready.Frequency
    if ($r.Raw.Count -ne $plan.Raw -or $r.Tail.N -ne $plan.LatencyBlocks * $plan.LatencyPerBlock -or
        $r.Tail.P99 -le 0 -or $r.Tail.P999 -lt $r.Tail.P99 -or $r.TailBlocks.Count -ne $plan.LatencyBlocks) {
        throw "$name had invalid sample or tail counts."
    }
    foreach ($block in $r.TailBlocks) {
        if ($block.N -ne $plan.LatencyPerBlock -or $block.P99 -le 0 -or $block.P999 -lt $block.P99) {
            throw "$name had an invalid tail block."
        }
    }
    $cumulative = $r.StartTerminals
    $counts = foreach ($window in $r.Raw) {
        $cumulative += $plan.RawPerWindow
        if ($window.N -ne $plan.RawPerWindow -or $window.WallTicks -lt $f * $plan.MinWallSeconds -or
            $window.CumulativeAcquires -ne 2 * $cumulative -or $window.CumulativeReports -ne 0 -or $window.CumulativeServerCalls -ne 0) {
            throw "$name had bad raw denominator, duration or terminal evidence."
        }
        $window.Bytes / [double]$window.N
    }
    $cpu = ($r.Raw.CpuTicks | Measure-Object -Sum).Sum / 1e7
    $wall = ($r.Raw.WallTicks | Measure-Object -Sum).Sum / [double]$f
    if ($cpu -lt $plan.MinCpuSecondsPerCell) { throw "$name had too little process CPU: $cpu s." }
    $n = $plan.Raw * $plan.RawPerWindow
    $p = $peer.Ready
    $cell = [ordered]@{
        Peer = $peer.Id; PhysicalSession = $p.PhysicalSession; Ordinal = $r.Ordinal;
        Profile = @($p.Runtime, $p.Gc, $p.Arch, $p.Processors, $p.Affinity, $p.Frequency);
        RawB = @($counts); BytesPerTerminal = ($r.Raw.Bytes | Measure-Object -Sum).Sum / [double]$n;
        N = $n; CPUSeconds = $cpu; CPUUsPerTerminal = $cpu * 1e6 / $n; WallSeconds = $wall; TerminalsPerSecond = $n / $wall;
        TailN = $r.Tail.N; P99Us = $r.Tail.P99 * 1e6 / $f; P999Us = $r.Tail.P999 * 1e6 / $f
    }
    $summary.Cells[$name] = $cell
    Save-Result
    Write-Host "$($name): $($cell.BytesPerTerminal) B/terminal, $($cell.TerminalsPerSecond)/s, $cpu CPU seconds"
    $cell
}

function Pair($a, $b) {
    if (($a.Profile -join '|') -cne ($b.Profile -join '|')) { throw 'Binary process profiles differ.' }
    [ordered]@{ SavedB = $a.BytesPerTerminal - $b.BytesPerTerminal; RateRatio = $b.TerminalsPerSecond / $a.TerminalsPerSecond;
        CpuRatio = $b.CPUUsPerTerminal / $a.CPUUsPerTerminal; P99Ratio = $b.P99Us / $a.P99Us; P999Ratio = $b.P999Us / $a.P999Us }
}

function Qualify-Stock($a, $other) {
    $r = Pair $a $other
    $range = ($a.RawB + $other.RawB) | Measure-Object -Min -Max
    $r.RawSpread = $range.Maximum - $range.Minimum
    $r.Checks = [ordered]@{
        Bytes = ($r.RawSpread -le 12); Rate = ($r.RateRatio -ge 0.97 -and $r.RateRatio -le 1.03);
        CPU = ($r.CpuRatio -ge 0.97 -and $r.CpuRatio -le 1.03); P99 = ($r.P99Ratio -ge 0.95 -and $r.P99Ratio -le 1.05);
        P999 = ($r.P999Ratio -ge 0.90 -and $r.P999Ratio -le 1.10)
    }
    $r.Valid = $false -notin $r.Checks.Values
    $r
}

function Accept($p, $aa) {
    $p.SavedB -gt [Math]::Max(64, 3 * $aa.RawSpread) -and $p.RateRatio -ge 0.97 -and $p.CpuRatio -le 1.03 -and
        $p.P99Ratio -le 1.05 -and $p.P999Ratio -le 1.10
}

try {
    git archive --format=tar --output=$archive $base
    if ($LASTEXITCODE -ne 0) { throw 'Could not export baseline.' }
    tar.exe -xf $archive -C $baseline
    if ($LASTEXITCODE -ne 0) { throw 'Could not unpack baseline.' }
    $stockFixture = Join-Path $baseline $fixture
    [void][IO.Directory]::CreateDirectory($stockFixture)
    foreach ($file in @('Program.cs', 'R06TerminalHosted.csproj')) {
        Copy-Item -LiteralPath (Join-Path $root "$fixture/$file") -Destination $stockFixture
    }
    Build 'A' $baseline
    Build 'B' $root
    if ($Smoke) {
        $a = Start-Peer 'A' $baseline
        $b = Start-Peer 'B' $root
        Run-Cell 'verify-AB-A' $a
        Run-Cell 'verify-AB-B' $b
        Run-Cell 'verify-BA-B' $b
        Run-Cell 'verify-BA-A' $a
        $summary.Status = 'FUNCTIONAL_ONLY_PASS'
        return
    }

    $a1 = Start-Peer 'stock-1' $baseline
    $a2 = Start-Peer 'stock-2' $baseline
    $aa = Qualify-Stock (Run-Cell 'AA-A1' $a1) (Run-Cell 'AA-A2' $a2)
    $summary.Gates.OpeningAA = $aa
    Save-Result
    Stop-Peer $a1
    Stop-Peer $a2
    if (!$aa.Valid) { $summary.Status = 'INCONCLUSIVE_HOSTED_OPENING_AA'; return }

    # Identical warmup for both formal peers. Retain each physical session through AB and BA.
    $a = Start-Peer 'A' $baseline
    $b = Start-Peer 'B' $root
    $forwardA = Run-Cell 'AB-A' $a
    $forwardB = Run-Cell 'AB-B' $b
    $reverseB = Run-Cell 'BA-B' $b
    $reverseA = Run-Cell 'BA-A' $a
    $closingAA = Qualify-Stock $forwardA $reverseA
    $summary.Gates.ClosingAA = $closingAA
    $aa.RawSpread = [Math]::Max($aa.RawSpread, $closingAA.RawSpread)
    $ab = Pair $forwardA $forwardB
    $ba = Pair $reverseA $reverseB
    $ab.Valid = Accept $ab $aa
    $ba.Valid = Accept $ba $aa
    $summary.Gates.AB = $ab
    $summary.Gates.BA = $ba
    if (!$closingAA.Valid) { $summary.Status = 'INCONCLUSIVE_HOSTED_CLOSING_AA'; return }
    if (!$ab.Valid -or !$ba.Valid) { $summary.Status = 'HOSTED_PAIRED_BUDGET_EXCEEDED'; return }
    $noise = [Math]::Max([Math]::Abs(1 - $aa.RateRatio), [Math]::Abs(1 - $closingAA.RateRatio))
    $summary.Status = if ($ab.RateRatio -lt 1 - $noise -and $ba.RateRatio -lt 1 - $noise) {
        'REPEATABLE_HOSTED_RATE_REGRESSION'
    } else { 'PAIRED_HOSTED_PASS' }
} catch {
    $summary.Status = 'ERROR'; $summary.Error = $_.ToString(); throw
} finally {
    $cleanupErrors = @(
        foreach ($peer in $peers) {
            try { Stop-Peer $peer } catch { $_.ToString() }
        }
    )
    if ($cleanupErrors.Count) {
        if (!$summary.Error) { $summary.Error = 'Failed to close a validation peer.' }
        $summary.CleanupErrors = $cleanupErrors
        $summary.Status = 'ERROR'
    }
    $summary.CompletedAt = [DateTimeOffset]::UtcNow.ToString('o')
    Save-Result
    Write-Host $summary.Status
    if ($cleanupErrors.Count) { throw ($cleanupErrors -join '; ') }
}
