$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Run only in the hosted Windows validation job.'
}
$env:TUNIT_MAX_PARALLEL_TESTS = '4'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NO_COLOR = '1'
$out=Join-Path $env:RUNNER_TEMP 'shm-1144-windows-focused'
New-Item -Path $out -ItemType Directory | Out-Null
$base='51f28babbeb6eb5c05eed40e3f1c1dbab640fab9'
$product='aa1eb03594acabd866020e61349d1ac7481483c6'
if ((git rev-parse "$base^{tree}") -ne '8014d3a27eaca2b3574d3451c6bba543143cb84d' -or (git rev-parse "$product^{tree}") -ne 'befafa3bb92e48034e9edcb7dcaaee7a9a1e6c54' -or
    (git show -s --format=%P $product) -ne 'c413b8addd33ce8be2d4ff975970e860a9881a3c 51f28babbeb6eb5c05eed40e3f1c1dbab640fab9') { throw 'wrong product commits or parents' }
git diff --quiet $product HEAD -- . ':!eng/perf/1144-shm-stage-current' ':!.github/workflows/verify-1144-shm-stage-20261208.yml' ':!test/SharpLink.LocalAllocation'
if ($LASTEXITCODE -ne 0) { throw 'wrong checked-out product tree' }
$unit='test/SharpLink.UnitTests/SharpLink.UnitTests.csproj'
$integration='test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj'
foreach ($project in @($unit,$integration)) {
    $name=[IO.Path]::GetFileNameWithoutExtension($project)
    dotnet build "$project" -c Release -m:4 --nologo --disable-build-servers 2>&1 |
      Tee-Object -FilePath (Join-Path $out "$name-build.log") | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "build $name failed" }
}
function Invoke-Group([string]$project,[string]$type,[int]$expected) {
    $file=Join-Path $out "$type.log"
    dotnet test --project "$project" -c Release --no-build --treenode-filter "/*/*/$type/*" 2>&1 |
      Tee-Object -FilePath $file | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "$type failed" }
    python eng/perf/1144-shm-stage-current/Verify-TestCount.py $file $expected
    if ($LASTEXITCODE -ne 0) { throw "$type census failed" }
}
Invoke-Group $unit 'SharedMemoryPipelineLifecycleTests' 11
Invoke-Group $unit 'SharedMemorySegmentPoolTests' 9
Invoke-Group $integration 'SharedMemoryTransportConnectionIntegrationTests' 32
