# Whole-system load comes from the independent same-window GetSystemTimes input.
# A missing member rejects its entire physical core across all quiet windows.
function Convert-QuietNativeSelectionWindow {
    param([Parameter(Mandatory)]$Window,[Parameter(Mandatory)][int[]]$ProcessorIds)
    $source='32 native LP positions plus independent same-window GetSystemTimes'
    $result=[ordered]@{
        Source=$source; Valid=$false; Reason=$null; ElapsedMs=$Window.ElapsedMilliseconds
        PerLogicalTotal=$null; SystemTimesTotal=$Window.GroupTotal; AgreementPp=$null
        MaxAgreementPp=1.0; GroupTotalOnly=$false; MissingLogical=@(); Readings=@{}; Counters=$Window.Counters
    }
    if($ProcessorIds.Count -ne 32 -or (($ProcessorIds|Sort-Object -Unique)-join ',') -cne ((0..31)-join ',') -or
       @($Window.Counters).Count -ne 33 -or $null -eq $Window.ElapsedMilliseconds -or
       ![double]::IsFinite([double]$Window.ElapsedMilliseconds) -or $Window.ElapsedMilliseconds -lt 750){
        $result.Reason='MissingTopologyOrCompleteWindow'
        return [pscustomobject]$result
    }
    $expected=[string[]](@('_Total')+$ProcessorIds)
    $seen=@{}; $readings=@{}; $missing=[Collections.Generic.List[int]]::new()
    foreach($counter in $Window.Counters){
        $name=[string]$counter.Name
        if($name -cnotin $expected -or $seen.ContainsKey($name)){
            $result.Reason="UnexpectedOrDuplicateNativePosition: $name"
            return [pscustomobject]$result
        }
        $seen[$name]=$true
        $pct=$counter.NativePercent
        if($null -eq $pct -or ![double]::IsFinite([double]$pct) -or $pct -lt 0 -or $pct -gt 100){
            if($name -cne '_Total'){$missing.Add([int]$name)}
            continue
        }
        $readings[$name]=[double]$pct
    }
    $result.MissingLogical=$missing.ToArray()
    $group=$Window.GroupTotal
    if($null -eq $group -or ![double]::IsFinite([double]$group) -or $group -lt 0 -or $group -gt 100){
        $result.Reason='InvalidGetSystemTimes'
        return [pscustomobject]$result
    }
    if($missing.Count -eq 0){
        if(!$readings.ContainsKey('_Total')){
            $result.Reason='InvalidNativeAggregateWithCompleteMembers'
            return [pscustomobject]$result
        }
        $result.PerLogicalTotal=[double]$readings['_Total']
        $result.AgreementPp=[Math]::Abs($result.PerLogicalTotal-[double]$group)
        if($result.AgreementPp -gt $result.MaxAgreementPp){
            $result.Reason='CompleteNativeAndSystemTotalsDisagree'
            return [pscustomobject]$result
        }
        $readings['_Total']=[Math]::Max($result.PerLogicalTotal,[double]$group)
    }else{
        $result.GroupTotalOnly=$true
        $readings['_Total']=[double]$group
    }
    $result.Readings=$readings
    $result.Valid=$true
    [pscustomobject]$result
}

function Get-CompletePhysicalCoreSet($Cores,$Windows){
    $valid=[Collections.Generic.List[object]]::new()
    $excluded=[Collections.Generic.List[object]]::new()
    [uint64]$mask=0
    foreach($core in $Cores){
        $failed=[Collections.Generic.List[object]]::new()
        for($i=0;$i -lt $Windows.Count;$i++){
            $absent=@($core.Threads|Where-Object {!$Windows[$i].Readings.ContainsKey([string]$_)})
            if($absent.Count){$failed.Add(@{Window=($i+1); MissingLogical=$absent})}
        }
        if($failed.Count){
            $mask=$mask -bor [uint64]$core.PhysicalMask
            $excluded.Add([pscustomobject]@{PhysicalMask=[uint64]$core.PhysicalMask; Siblings=$core.Threads; Missing=$failed.ToArray()})
        }else{
            $valid.Add($core)
        }
    }
    @{Complete=$valid.ToArray(); Excluded=$excluded.ToArray(); ExcludedMask=$mask}
}
