# Offline processing only. No kernel session, symbol server, or live process access.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][string] $TraceEventDll
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Directory).ProviderPath
$meta = Get-Content -Raw -LiteralPath (Join-Path $root 'validated.json') | ConvertFrom-Json
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $TraceEventDll).ProviderPath)
$clr = [Guid]'e13c0d23-ccbc-4e12-931b-d9cc2eee27e4'
$roles = @{ ([int]$meta.clientPid) = 'client'; ([int]$meta.serverPid) = 'server' }
$seen = @{}
$ticks = [Collections.Generic.List[object]]::new()
$log = [Microsoft.Diagnostics.Tracing.Etlx.TraceLog]::OpenOrConvert((Join-Path $root 'capture.etl'))
try {
    foreach ($event in $log.Events) {
        if ($event.ProviderGuid -ne $clr) { continue }
        $processId = [int]$event.ProcessID
        if (!$roles.ContainsKey($processId)) { throw "Unexpected CLR PID $processId" }
        $seen[$processId] = $true
        if ($event -isnot [Microsoft.Diagnostics.Tracing.Parsers.Clr.GCAllocationTickTraceData]) { continue }
        $frames = [Collections.Generic.List[string]]::new()
        $frame = [Microsoft.Diagnostics.Tracing.Etlx.TraceLogExtensions]::CallStack($event)
        while ($null -ne $frame) {
            $method = $frame.CodeAddress.FullMethodName
            if (!$method) { $method = '0x{0:x}' -f $frame.CodeAddress.Address }
            $frames.Add($method)
            $frame = $frame.Caller
        }
        $site = $frames | Where-Object { $_ -match 'SharpLink\.' } | Select-Object -First 1
        if (!$site) { $site = if ($frames.Count) { '(other or unresolved)' } else { '(missing stack)' } }
        $ticks.Add([pscustomobject]@{
            Role = $roles[$processId]
            Pid = $processId
            Tid = $event.ThreadID
            Milliseconds = $event.TimeStampRelativeMSec
            Qpc = $event.TimeStampQPC
            Type = $event.TypeName
            Site = $site
            Stack = $frames -join ' <- '
        })
    }
}
finally {
    $log.Dispose()
}

if ($seen.Count -ne 2) { throw 'The ETL lacks events from one or both peers.' }
if (!$ticks.Count) { throw 'No CLR allocation ticks. Inconclusive.' }
$ticks | Export-Csv -LiteralPath (Join-Path $root 'ticks.csv') -NoTypeInformation -Encoding UTF8
$summary = $ticks | Group-Object Role, Type, Site | Sort-Object Count -Descending | ForEach-Object {
    [pscustomobject]@{
        Role = $_.Group[0].Role
        Type = $_.Group[0].Type
        Site = $_.Group[0].Site
        Samples = $_.Count
    }
}
$summary | Export-Csv -LiteralPath (Join-Path $root 'sites.csv') -NoTypeInformation -Encoding UTF8
$summary | Where-Object Site -Match 'SharpLink\.' | Select-Object -First 20 | Format-Table -Wrap
Write-Host "TraceEvent $($assembly.GetName().Version), $($meta.cell), $($ticks.Count) ticks across process lifetimes."
foreach ($role in $roles.Values) {
    if (!($ticks | Where-Object { $_.Role -eq $role -and $_.Site -match 'SharpLink\.' })) {
        throw "No resolved SharpLink allocation stacks for $role. Inconclusive."
    }
}
