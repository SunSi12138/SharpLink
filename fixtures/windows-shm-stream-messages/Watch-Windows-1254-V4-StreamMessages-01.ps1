[CmdletBinding()]
param([ValidateRange(60,1800)][int]$WaitSeconds=900)
$ErrorActionPreference='Stop'
$readyPath=Join-Path $PSScriptRoot 'READY-1254-V4-STREAM-MESSAGES-01.json'
$r=Get-Content -Raw -LiteralPath $readyPath | ConvertFrom-Json -AsHashtable -DateKind String
$e=$r.TicketExpected
$q=Join-Path $env:LOCALAPPDATA 'SharpLinkPerf\20261207\queue.md'
$exitPath=Join-Path $PSScriptRoot 'runner-1254-v4-stream-messages-exit-01.json'
$claimPath=Join-Path $PSScriptRoot 'ticket-1254-v4-stream-messages-consumed-01.json'
if((Test-Path -LiteralPath $e.ResultDirectory) -or (Test-Path -LiteralPath $claimPath) -or
   (Test-Path -LiteralPath $r.ArmReceipt) -or (Test-Path -LiteralPath $r.TicketPath)){
    throw 'This slot already has a listener, ticket or run. Require a new slot rather than reusing it.'
}
function Publish-Once([string]$path,$value){
    $tmp="$path.$PID.tmp"
    [IO.File]::WriteAllText($tmp,(ConvertTo-Json -InputObject $value -Depth 16)+[char]10)
    [IO.File]::Move($tmp,$path)
}
function Exact-Grant($candidate,$raised,$deadline){
    if(!$candidate -or $candidate.State -cne 'ASSIGNED_PENDING_RUNNER_NATIVE_ADMISSION' -or
       $candidate.Started -ne $false -or $candidate.Slot -cne $r.Slot -or $candidate.ListenerPid -ne $PID -or
       $candidate.ArmReceipt -ne $r.ArmReceipt -or !$candidate.Proof -or
       ($candidate.Sequence -join ',') -cne ($r.Sequence -join ',') -or
       $candidate.FixedAffinity.ServerMask -ne $e.FixedAffinity.ServerMask -or
       $candidate.FixedAffinity.ClientMask -ne $e.FixedAffinity.ClientMask -or
       @($e.Keys | Where-Object { $_ -ne 'FixedAffinity' -and $candidate[$_] -ne $e[$_] }).Count){
        return $false
    }
    $issued=[DateTimeOffset]::Parse($candidate.IssuedAt)
    $now=[DateTimeOffset]::Now
    if ($issued -lt $raised -or $issued -gt $now -or $now -ge $deadline -or
        [DateTimeOffset]::Parse($candidate.LatestStart) -le $now){return $false}
    $body=Get-Content -Raw -LiteralPath $q
    $owners=[regex]::Matches($body,'(?m)^<!-- active-owner: ([a-z0-9-]+) -->[ \t]*\r?$')
    $slots=[regex]::Matches($body,'(?m)^<!-- slot: ([a-z0-9-]+) -->[ \t]*\r?$')
    $owners.Count -and $slots.Count -and $owners[-1].Groups[1].Value -ceq $e.RequiredOwner -and
        $slots[-1].Groups[1].Value -ceq $r.Slot
}
$raised=[DateTimeOffset]::Now
$deadline=$raised.AddSeconds($WaitSeconds)
$watch=[IO.FileSystemWatcher]::new((Split-Path $r.TicketPath),[IO.Path]::GetFileName($r.TicketPath))
$watch.NotifyFilter=[IO.NotifyFilters]'FileName, LastWrite, CreationTime'
$watch.EnableRaisingEvents=$true
$grant=$null
try{
    Publish-Once $r.ArmReceipt ([ordered]@{At=$raised.ToString('o');State='ARMED_LISTENER_WAITING';
        Slot=$r.Slot;TicketPath=$r.TicketPath;ListenerPid=$PID;PID=$PID;Started=$false;LockHeld=$false;
        ExpiresAt=$deadline.ToString('o');ResultDirectory=$e.ResultDirectory;FixtureLauncher=$e.FixtureLauncher;
        RequiredOwner=$e.RequiredOwner;AdmissionPolicyId=$e.AdmissionPolicyId;Ready=$readyPath;Priority=$r.Priority})
    Write-Output "ARMED $PID until $($deadline.ToString('o')); waiting for $($r.TicketPath)."
    while([DateTimeOffset]::Now -lt $deadline){
        if(Test-Path -LiteralPath $r.TicketPath){
            try {
                $candidate=Get-Content -Raw -LiteralPath $r.TicketPath|ConvertFrom-Json -AsHashtable -DateKind String
                if(Exact-Grant $candidate $raised $deadline){$grant=$candidate;break}
            } catch [System.Management.Automation.RuntimeException] {
                # An in-progress atomic publication or unparseable ticket cannot authorize a launch.
            }
        }
        $null=$watch.WaitForChanged(([IO.WatcherChangeTypes]'Created,Changed,Renamed'),4000)
    }
}finally{$watch.Dispose()}
$receipt=[ordered]@{At=[DateTimeOffset]::Now.ToString('o');Slot=$r.Slot;Ticket=$r.TicketPath;LauncherPid=$PID}
if(!$grant){
    $receipt.Outcome='ARM_EXPIRED_NO_VALID_TICKET'
    Publish-Once $exitPath $receipt
    Write-Output 'No live exact ticket. No lock or formal peer started.'
    return
}
Publish-Once $claimPath $receipt
Write-Output "Consuming $($grant.Slot)."
try {
    & $e.FixtureLauncher -RunFormal -Handoff $r.TicketPath -Batch $r.Slot -LatestStart ([DateTimeOffset]::Parse($grant.LatestStart)) -ServerMask $e.FixedAffinity.ServerMask -ClientMask $e.FixedAffinity.ClientMask
    $receipt.Outcome='Returned'
} catch {
    $receipt.Outcome='RejectedOrFailed';$receipt.Error=$_.Exception.Message
    throw
} finally {
    $receipt.Returned=[DateTimeOffset]::Now.ToString('o')
    Publish-Once $exitPath $receipt
}
