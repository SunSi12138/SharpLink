$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'This short pool witness is GitHub-hosted Windows only.'
}
$source=(Get-Location).Path
$root=Join-Path $env:RUNNER_TEMP 'shm-1144-pool-witness'
$receipts=Join-Path $root 'receipts'
[void][IO.Directory]::CreateDirectory($receipts)
$env:DOTNET_TieredCompilation='0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$roots=@{ A='51f28babbeb6eb5c05eed40e3f1c1dbab640fab9'; B='aa1eb03594acabd866020e61349d1ac7481483c6' }
$trees=@{ A='8014d3a27eaca2b3574d3451c6bba543143cb84d'; B='befafa3bb92e48034e9edcb7dcaaee7a9a1e6c54' }

function Verify-Exit([string] $message) { if ($LASTEXITCODE -ne 0) { throw $message } }
function Build-Arm([string]$arm) {
    $commit=$roots[$arm]
    if ((git rev-parse "$commit^{tree}") -ne $trees[$arm]) { throw "Wrong exact input $arm" }
    $archive=Join-Path $root "$arm.tar"
    $work=Join-Path $root $arm
    [void][IO.Directory]::CreateDirectory($work)
    git archive --format=tar -o $archive $commit
    Verify-Exit "Cannot export $arm"
    tar.exe -xf $archive -C $work
    Verify-Exit "Cannot extract $arm"
    $sourceFixture=Join-Path $source 'test/SharpLink.LocalAllocation'
    $fixture=Join-Path $work 'test/SharpLink.LocalAllocation'
    if (Test-Path $fixture) { throw 'The fixture must not replace a product file.' }
    Copy-Item -Recurse -LiteralPath $sourceFixture -Destination $fixture
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ShmStagePoolWitness.cs') -Destination (Join-Path $work 'src/SharpLink.Runtime/Transport')
    & (Join-Path $PSScriptRoot 'Add-SpillWitness.ps1') -Root $work
    python (Join-Path $PSScriptRoot 'Instrument.py') $work $arm
    Verify-Exit "Pinned pool instrumentation did not apply $arm"
    Push-Location $work
    try {
        dotnet build (Join-Path $fixture 'SharpLink.LocalAllocation.csproj') -c Release --disable-build-servers -m:4 --nologo 2>&1 |
            Tee-Object -FilePath (Join-Path $receipts "build-$arm.log") | Write-Host
        Verify-Exit "Unable to build $arm"
    } finally { Pop-Location }
    return (Join-Path $fixture 'bin/Release/net10.0/SharpLink.Benchmarks.exe')
}
function Start-Peer($exe,$role,$folder,$prefix,$profile) {
    $psi=[Diagnostics.ProcessStartInfo]::new($exe)
    $psi.WorkingDirectory=$folder
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    foreach ($arg in @($role,$profile,$folder,$prefix,'0','hosted-witness')) { $psi.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($psi)
}
function Stop-Peer($peer) {
    if ($null -ne $peer) {
        try { if (!$peer.HasExited) { $peer.Kill(); $peer.WaitForExit() } } finally { $peer.Dispose() }
    }
}
function Run-Witness($exe,$arm,$profile) {
    $isSpill=$profile -eq 'shm-spill-c1'
    $ring=if ($isSpill) {65536} else {262144}
    $n=if ($isSpill) {1024} else {128}
    $folder=Join-Path $receipts "$arm-$profile"
    [void][IO.Directory]::CreateDirectory($folder)
    $prefix='Local\SharpLinkStagePoolWitness-' + [guid]::NewGuid().ToString('N')
    $s=$null; $c=$null
    try {
        $s=Start-Peer $exe server $folder $prefix $profile
        $deadline=[DateTimeOffset]::UtcNow.AddSeconds(25)
        while (!(Test-Path (Join-Path $folder 'endpoint.txt'))) {
            if ($s.HasExited -or [DateTimeOffset]::UtcNow -ge $deadline) { throw "Server did not attach in $arm-$profile" }
            Start-Sleep -Milliseconds 35
        }
        $c=Start-Peer $exe client $folder $prefix $profile
        if (!$c.WaitForExit(60000) -or $c.ExitCode -ne 0) { throw "Client fixture failed in $arm-$profile" }
        if (!$s.WaitForExit(15000) -or $s.ExitCode -ne 0) { throw "Server did not drain in $arm-$profile" }
        $spid=$s.Id; $cpid=$c.Id
    } finally { try { Stop-Peer $c } finally { Stop-Peer $s } }
    $cj=Get-Content -LiteralPath (Join-Path $folder 'client.json') -Raw | ConvertFrom-Json -AsHashtable
    $sj=Get-Content -LiteralPath (Join-Path $folder 'server.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($cj.Meta.Pid -ne $cpid -or $sj.Meta.Pid -ne $spid -or $cj.Meta.PhysicalSession -ne $sj.Meta.PhysicalSession -or
        [Guid]$cj.Meta.PhysicalSession -eq [Guid]::Empty -or $cj.Meta.Mode -ne $profile -or $sj.Meta.Mode -ne $profile -or
        $cj.Meta.Transport -ne 'Windows SHM' -or $sj.Meta.Transport -ne 'Windows SHM' -or
        $cj.Meta.Concurrency -ne 1 -or $sj.Meta.Concurrency -ne 1 -or $cj.Meta.Runtime -ne $sj.Meta.Runtime -or
        ($cj.Windows.Kind -join ',') -ne 'warmup,witness' -or ($sj.Windows.Kind -join ',') -ne 'warmup,witness') { throw 'Wrong physical pairing or mode' }
    $cw=$cj.Windows[-1]; $sw=$sj.Windows[-1]
    if (!$cw.Valid -or !$sw.Valid -or !$cw.Raw.Final.SharedMemoryReadWait -or !$sw.Raw.Final.SharedMemoryReadWait -or
        $cw.Success -ne $n -or $sw.Service.Calls -ne $n -or $cw.Staging.Epochs -ne 0) { throw "Wrong shape or not drained: $arm-$profile" }
    if ($isSpill) {
        if ($cw.Spill.Drains -ne $n -or $cw.Spill.Bytes -ne (98347L*$n) -or $cw.Spill.PendingWaits -lt .99*$n -or
            $sw.Staging.Epochs -ne $n -or $sw.Staging.PrefixBytes -le 0) { throw 'No matched actual stage/spill/suspended wire wait.' }
    } elseif ($sw.Staging.Epochs -ne 0 -or $sw.Staging.PrefixBytes -ne 0 -or $cw.Spill.PendingWaits -ne 0) {
        throw 'No-stage negative control unexpectedly staged or waited for writer space.'
    }
    $expected=if (!$isSpill) { @{} } elseif ($arm -eq 'A') { @{'stock-first'=$n;'stock-next'=$n} } else { @{'candidate-head'=$n;'candidate-next'=$n} }
    foreach ($k in $sw.Pool.Keys) {
        $p=$sw.Pool[$k]
        $r=if ($expected.ContainsKey($k)) {$expected[$k]} else {0}
        $minimumOnly=$r -gt 0 -and $k.EndsWith('-next')
        if (($minimumOnly -and $p.Rents -lt $r) -or (!$minimumOnly -and $p.Rents -ne $r) -or
            $p.Rents -ne ($p.FirstHits+$p.FallbackHits+$p.Misses) -or $p.Returns -ne $p.Rents -or
            $p.Returns -ne ($p.ReturnFirst+$p.ReturnViaScan+$p.ReturnDrop) -or $p.PhysicalReturns -ne $p.Rents -or
            $p.CrossThreadReturns -gt $p.Rents -or $p.CrossSlotReturns -gt $p.CrossThreadReturns -or $cw.Pool[$k].Rents -ne 0) {
            throw "Unexpected pool accounting in $arm-${profile}: $k"
        }
    }
    $result=[ordered]@{ Arm=$arm; Product=$roots[$arm]; Profile=$profile; RingBytes=$ring; Calls=$n;
        Runtime=$cj.Meta.Runtime; Stage=$sw.Staging; Spill=$cw.Spill; ServerPool=$sw.Pool }
    Write-Host ('WITNESS: ' + (ConvertTo-Json -InputObject $result -Depth 10 -Compress))
    return $result
}
$rows=[Collections.Generic.List[object]]::new()
try {
    $a=Build-Arm A
    $b=Build-Arm B
    $rows.Add((Run-Witness $a A 'shm-spill-c1'))
    $rows.Add((Run-Witness $b B 'shm-spill-c1'))
    $rows.Add((Run-Witness $b B 'shm-nostage-c1'))
} finally {
    ConvertTo-Json -InputObject @{ Scope='ownership and pool-mechanism census, not timing'; Rows=$rows.ToArray() } -Depth 12 |
        Set-Content -LiteralPath (Join-Path $receipts 'summary.json') -Encoding utf8
}
