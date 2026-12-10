function Resolve-FixedRoles($masks,$physical) {
    $roles=@{}
    foreach($role in 'server','client'){
        $inputMask=if($role -eq 'server'){$masks.ServerMask}else{$masks.ClientMask}
        [uint64]$mask=0
        if($inputMask -is [string] -or ![uint64]::TryParse([string]$inputMask,[ref]$mask) -or
           [System.Numerics.BitOperations]::PopCount($mask) -ne 4){
            throw "The new ticket must specify a numeric four-LP $role mask."
        }
        [uint64]$resolved=0
        $picked=@(foreach($core in $physical[$role]){
            [uint64]$selected=[uint64]$core.PhysicalMask -band $mask
            if(!$selected){continue}
            $thread=@($core.Threads | Where-Object {$selected -band ([uint64]1 -shl $_)})
            if($thread.Count -ne 1){throw "The $role mask selects SMT siblings in one core."}
            $resolved=$resolved -bor $selected
            @{PhysicalMask=$core.PhysicalMask;Threads=$core.Threads;Pin=$thread[0]}
        })
        if($picked.Count -ne 4 -or $resolved -ne $mask){
            throw "The $role mask must select one thread per physical core on its assigned real CCD."
        }
        $roles[$role]=@{Mask=$mask;Logical=@($picked | ForEach-Object {$_.Pin});Cores=$picked}
    }
    if($roles.server.Mask -band $roles.client.Mask){throw 'Fixed masks overlap.'}
    $roles
}

function Test-FixedNativeTriplet($roles,[object[]]$samples){
    $invalid=[Collections.Generic.List[object]]::new()
    $overloaded=[Collections.Generic.List[object]]::new()
    $missing=[Collections.Generic.List[object]]::new()
    $whole=[Collections.Generic.List[object]]::new()
    $cores=[Collections.Generic.List[object]]::new()
    if($samples.Count -ne 3){$invalid.Add(@{Reason='WrongWindowCount';Observed=$samples.Count})}
    for($i=0;$i -lt $samples.Count;$i++){
        $sample=$samples[$i]; $ordinal=$i+1
        if(!$sample.Valid -or !$sample.Readings.ContainsKey('_Total')){
            $invalid.Add(@{Window=$ordinal;Reason=$sample.Reason})
            continue
        }
        $total=[double]$sample.Readings['_Total']
        $whole.Add(@{Window=$ordinal;Percent=$total;GroupTotalOnly=$sample.GroupTotalOnly})
        if($total -gt 10){$overloaded.Add(@{Window=$ordinal;Type='WholeHost';Percent=$total;Limit=10})}
        foreach($role in 'server','client'){
            foreach($core in $roles[$role].Cores){
                $absent=@($core.Threads | Where-Object {!$sample.Readings.ContainsKey([string]$_)})
                if($absent.Count){
                    $missing.Add(@{Window=$ordinal;Role=$role;Core=$core.PhysicalMask;Logical=$absent})
                }
                # A partial sum is only a lower bound, never evidence of quiet.
                $known=@($core.Threads | Where-Object {$sample.Readings.ContainsKey([string]$_)})
                $sum=$null
                if($known.Count){
                    $sum=0.0
                    foreach($lp in $known){$sum+=[double]$sample.Readings[[string]$lp]}
                }
                $cores.Add(@{Window=$ordinal;Role=$role;Core=$core.PhysicalMask;Pin=$core.Pin;Siblings=$core.Threads;
                    Complete=($absent.Count -eq 0);KnownSiblingSum=$sum})
                if($null -ne $sum -and $sum -gt 20){
                    $overloaded.Add(@{Window=$ordinal;Type='FixedPhysicalCore';Role=$role;Core=$core.PhysicalMask;
                        ObservedLowerBound=$sum;Complete=($absent.Count -eq 0);Limit=20})
                }
            }
        }
    }
    $decision=if($overloaded.Count){'RejectedLoad'}elseif($invalid.Count){'InvalidNativeTriplet'}
        elseif($missing.Count){'MissingSelectedLogical'}else{'Pass'}
    @{Decision=$decision;WindowCount=$samples.Count;WholeHost=$whole.ToArray();FixedCores=$cores.ToArray();
        Invalid=$invalid.ToArray();Overloaded=$overloaded.ToArray();Missing=$missing.ToArray()}
}
