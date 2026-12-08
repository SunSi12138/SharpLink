function Resolve-T04GuestRoles($topology,[uint64]$allowed) {
    $cores=@($topology|Where-Object Type -ceq 'Core'|Sort-Object Mask)
    if(@($cores|Where-Object Group -ne 0).Count){throw 'Unsupported processor group; no measurement peers may start'}
    $choices=@(
        foreach($core in $cores){
            [uint64]$usable=[uint64]$core.Mask -band $allowed
            if(!$usable){continue}
            $lp=@(0..63|Where-Object {($usable -band ([uint64]1 -shl $_)) -ne 0})
            [pscustomobject]@{CoreMask=[uint64]$core.Mask; AllowedMask=$usable; Logical=$lp; OneLP=([uint64]1 -shl $lp[0])}
        }
    )
    if($choices.Count -ge 4){
        $kind='Four guest cores; each role has two cores with one allowed LP per core'
        $s=@($choices[0],$choices[1])
        $c=@($choices[2],$choices[3])
        [uint64]$server=$s[0].OneLP -bor $s[1].OneLP
        [uint64]$client=$c[0].OneLP -bor $c[1].OneLP
    }else{
        # The public Windows guest observed two cores with two virtual SMT
        # siblings each. Give each endpoint a different whole guest core.
        # Neither shares a guest logical processor or a guest core with the other.
        $whole=@($choices|Where-Object { $_.Logical.Count -eq 2 -and $_.AllowedMask -eq $_.CoreMask })
        if($whole.Count -ne 2){throw 'No two disjoint complete guest core groups with two vCPUs per role'}
        $kind='Two guest cores; each role owns one different whole core and its two virtual siblings'
        $s=@($whole[0])
        $c=@($whole[1])
        [uint64]$server=$s[0].AllowedMask
        [uint64]$client=$c[0].AllowedMask
    }
    [uint64]$seen=0
    foreach($part in ($s+$c)){
        if($seen -band $part.CoreMask){throw 'Guest core placement overlaps'}
        $seen=$seen -bor $part.CoreMask
    }
    if(($server -band $client) -or !$server -or !$client){throw 'Guest role masks overlap'}
    [ordered]@{Kind=$kind; LogicalPerRole=2; ServerMask=$server;ClientMask=$client;
        ServerCoreMasks=@($s.CoreMask); ClientCoreMasks=@($c.CoreMask); CoreChoices=$choices;
        ServerLogical=@(0..63|Where-Object {($server -band ([uint64]1 -shl $_)) -ne 0});
        ClientLogical=@(0..63|Where-Object {($client -band ([uint64]1 -shl $_)) -ne 0})}
}

function Get-GuestPlacement {
    Add-Type -Path (Join-Path $PSScriptRoot 'WindowsPerfNative.cs')
    $topology=[WindowsPerfNative]::Topology()
    $hostProcess=[Diagnostics.Process]::GetCurrentProcess()
    try{[uint64]$allowed=$hostProcess.ProcessorAffinity.ToInt64()}
    finally{$hostProcess.Dispose()}
    $layout=[ordered]@{CPU=(Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' -Name ProcessorNameString).ProcessorNameString.Trim();
        Allowed=$allowed;Relations=$topology;TopologyScope='Windows guest-visible core masks and logical affinity only; not physical host placement'}
    Save-Json 'guest-topology.json' $layout
    $roles=Resolve-T04GuestRoles $topology $allowed
    foreach($key in $roles.Keys){$layout[$key]=$roles[$key]}
    Save-Json 'guest-topology.json' $layout
    return $layout
}
