param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)

function Update-Source([string]$Relative, [scriptblock]$Update) {
    $path = Join-Path $Root $Relative
    $text = [IO.File]::ReadAllText($path)
    $eol = if ($text.Contains([string][char]13 + [string][char]10)) { [string][char]13 + [string][char]10 } else { [string][char]10 }
    $lf = [string][char]10
    $updated = & $Update $text.Replace(([string][char]13 + $lf), $lf)
    if ($updated -eq $text.Replace(([string][char]13 + $lf), $lf)) { throw "$Relative was not instrumented" }
    [IO.File]::WriteAllText($path, $updated.Replace($lf, $eol), $utf8)
}

function Insert-Unique([string]$Text, [string]$Old, [string]$New) {
    $eol = [string][char]10
    $crlf = [string][char]13 + $eol
    $Old = $Old.Replace($crlf, $eol)
    $New = $New.Replace($crlf, $eol)
    if ([regex]::Matches($Text, [regex]::Escape($Old)).Count -ne 1) { throw "Ambiguous diagnostic seam: $Old" }
    return $Text.Replace($Old, $New)
}

# Both arms count the same leaf continuation: the CLR awaiter called OnCompleted after
# seeing the space pulse pending. No attempt or just-armed pulse is counted as suspension.
Update-Source 'src/SharpLink.Runtime/Transport/SharedMemoryAsyncPulse.cs' {
    param($s)
    $s = Insert-Unique $s '    private int _completed;' @"
    private int _completed;
    private readonly bool _countSpaceContinuations;
    private long _spaceContinuations;

    internal SharedMemoryAsyncPulse(bool countSpaceContinuations = false)
        => _countSpaceContinuations = countSpaceContinuations;

    internal long ExperimentSpaceContinuations => Volatile.Read(ref _spaceContinuations);
"@
    return Insert-Unique $s '        => _source.OnCompleted(continuation, state, token, flags);' @"
    {
        if (_countSpaceContinuations)
            _spaceContinuations++;
        _source.OnCompleted(continuation, state, token, flags);
    }
"@
}
Update-Source 'src/SharpLink.Runtime/Transport/SharedMemoryControlChannel.cs' {
    param($s)
    $s = Insert-Unique $s 'private readonly SharedMemoryAsyncPulse _spaceAvailable = new();' 'private readonly SharedMemoryAsyncPulse _spaceAvailable = new(countSpaceContinuations: true);'
    return Insert-Unique $s '    internal bool HasPendingDataWait' @"
    internal long ExperimentSpaceContinuations => _spaceAvailable.ExperimentSpaceContinuations;

    internal bool HasPendingDataWait
"@
}
Update-Source 'src/SharpLink.Runtime/Transport/SharedMemoryPipelines.cs' {
    param($s)
    $s = Insert-Unique $s '    private PooledSpillBuffer? _spill;' @"
    private PooledSpillBuffer? _spill;
    private long _experimentNonemptySpillDrains;
    private long _experimentSpillBytes;

    internal (long Drains, long Bytes, long SpaceContinuations) CaptureExperimentSpill()
        => (Volatile.Read(ref _experimentNonemptySpillDrains), Volatile.Read(ref _experimentSpillBytes),
            _control.ExperimentSpaceContinuations);
"@
    $eol = [string][char]10
    return Insert-Unique $s ('    {' + $eol + '        while (_spill is not null && _spill.WrittenCount != 0)') @"
    {
        if (_spill is { WrittenCount: > 0 } countedSpill)
        {
            _experimentNonemptySpillDrains++;
            _experimentSpillBytes += countedSpill.WrittenCount;
        }
        while (_spill is not null && _spill.WrittenCount != 0)
"@
}
# The same temporary counters are added to both readers. The raw windows
# sample after each physical drain, outside the measured allocation brackets.
Update-Source 'src/SharpLink.Runtime/Transport/SharedMemoryPipelines.cs' {
    param($s)
    $stageField = if ($s.Contains('    private PooledReadBuffer? _staging;')) {
        '    private PooledReadBuffer? _staging;'
    } else {
        '    private PooledReadBuffer _staging;'
    }
    $s = Insert-Unique $s $stageField @"
$stageField
    private long _experimentStagingEpochs;
    private long _experimentStagingPrefixBytes;

    internal (long Epochs, long PrefixBytes) CaptureExperimentStaging()
        => (Volatile.Read(ref _experimentStagingEpochs), Volatile.Read(ref _experimentStagingPrefixBytes));
"@
    $eol = [string][char]10
    return Insert-Unique $s ('            if (shouldStage)' + $eol + '            {') @"
            if (shouldStage)
            {
                _experimentStagingEpochs++;
                _experimentStagingPrefixBytes += remaining;
"@
}
