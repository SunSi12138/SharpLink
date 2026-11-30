$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (Get-Location).Path
$out = Join-Path $repo 'c04-results'
$work = Join-Path $env:RUNNER_TEMP 'c04longc1'
New-Item -ItemType Directory -Path $out, $work | Out-Null

$dotnet = Join-Path $env:DOTNET_INSTALL_DIR 'dotnet.exe'
$python = (Get-Command python -ErrorAction Stop).Source
$arms = @(
    @{ Name = 'A'; Head = '29e47081b638e880980748bbc3c969c4ffb662d2'; Tree = '34b197fa8b521735e1cd0c364a3b0d999af832f8' }
    @{ Name = 'B'; Head = 'f19b5327cfef44659212eea5146aa2875fe7cff7'; Tree = 'eebd402e7f72fb0153650329ae6b8d7cf367ca5c' }
)
$apps = @{}
$identity = [ordered]@{
    workflow_sha = $env:GITHUB_SHA
    workflow_ref = $env:GITHUB_REF
    run_id = $env:GITHUB_RUN_ID
    run_attempt = $env:GITHUB_RUN_ATTEMPT
    runner_os = $env:RUNNER_OS
    runner_arch = $env:RUNNER_ARCH
    image_os = $env:ImageOS
    image_version = $env:ImageVersion
    processor = $env:PROCESSOR_IDENTIFIER
    logical_processors = $env:NUMBER_OF_PROCESSORS
    python = (& $python --version)
    git = (git --version)
    arms = $arms
}
$identity | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'identities.json')

foreach ($arm in $arms) {
    $checkout = Join-Path $work ($arm.Name + 'src')
    $app = Join-Path $work ($arm.Name + 'app')
    git merge-base --is-ancestor $arm.Head HEAD
    if ($LASTEXITCODE -ne 0) { throw "Validation branch must descend from exact commit $($arm.Head)." }
    git -c core.autocrlf=false worktree add --detach $checkout $arm.Head
    if ($LASTEXITCODE -ne 0) { throw "Worktree creation failed for $($arm.Head)." }
    Push-Location $checkout
    try {
        $head = git rev-parse HEAD
        if ($LASTEXITCODE -ne 0 -or $head -ne $arm.Head) { throw "Unexpected HEAD for $($arm.Name): $head" }
        $tree = git rev-parse 'HEAD^{tree}'
        if ($LASTEXITCODE -ne 0 -or $tree -ne $arm.Tree) { throw "Unexpected tree for $($arm.Name): $tree" }
        $dirty = git status --porcelain --untracked-files=no
        if ($LASTEXITCODE -ne 0 -or $dirty) { throw "Modified tracked source before build: $dirty" }
        $sdk = & $dotnet --version
        if ($LASTEXITCODE -ne 0 -or $sdk -ne '10.0.115') { throw "Wrong SDK: $sdk" }

        New-Item -ItemType Directory -Path $app | Out-Null
        Copy-Item -LiteralPath @((Join-Path $PSScriptRoot 'C04.csproj'), (Join-Path $PSScriptRoot 'Program.cs')) -Destination $app
        $project = Join-Path $app 'C04.csproj'
        & $dotnet build $project -c Release -m:1 "-p:SharpLinkRoot=$checkout" -p:NuGetAudit=false -p:UseSharedCompilation=false 2>&1 |
            Tee-Object -FilePath (Join-Path $out "$($arm.Name)-build.log")
        if ($LASTEXITCODE -ne 0) { throw "Build failed for $($arm.Name)." }
        $dirty = git status --porcelain --untracked-files=no
        if ($LASTEXITCODE -ne 0 -or $dirty) { throw "Modified tracked source after build: $dirty" }

        $apps[$arm.Name] = Join-Path $app 'bin/Release/net10.0/C04.dll'
        $generated = Join-Path $app 'obj/Release/net10.0/generated'
        if (-not (Test-Path -LiteralPath $generated -PathType Container)) { throw "Generated source missing for $($arm.Name)." }
        Copy-Item -LiteralPath $generated -Destination (Join-Path $out "$($arm.Name)-generated") -Recurse
        Get-ChildItem -LiteralPath (Split-Path -Parent $apps[$arm.Name]) -File |
            ForEach-Object {
                [ordered]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() }
            } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out "$($arm.Name)-binary-hashes.json")
    } finally {
        Pop-Location
    }
}

Push-Location $work
try {
    & $python (Join-Path $PSScriptRoot 'study.py') $dotnet $apps['A'] $apps['B'] (Join-Path $out 'timing') 2>&1 |
        Tee-Object -FilePath (Join-Path $out 'driver.log')
    if ($LASTEXITCODE -ne 0) { throw 'C04 long-window preflight or study gate did not pass; see driver.log and timing artifacts.' }
} finally {
    Pop-Location
}
