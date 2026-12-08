param([Parameter(Mandatory)][string]$Checkout,[Parameter(Mandatory)][string]$Companion)
$ErrorActionPreference='Stop'
$p=Join-Path $Checkout 'test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs'
$source=[IO.File]::ReadAllText($p).Replace([string][char]13,'')
function Mark([string]$a,[string]$b){
    $a=$a.Replace([string][char]13,'')
    $b=$b.Replace([string][char]13,'')
    if([regex]::Matches($script:source,[regex]::Escape($a)).Count -ne 1){throw "Reader fixture marker not unique: $a"}
    $script:source=$script:source.Replace($a,$b)
}
Mark @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
'@ @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        var castCache = ReadCastCacheAttribution.FromEnvironment();
        var injectPositive = Environment.GetEnvironmentVariable("SHARPLINK_READ_DRIVER_POSITIVE") == "1";
        // Alternate reset placement is a separate diagnostic only. The ordinary
        // path keeps the original warmup inside its no-GC reservation.
        if (castCache?.WarmBeforeReset == true)
            for (var i = 0; i < 1_000; i++)
                round();
        castCache?.ArmUnload();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        castCache?.ObserveFinalGc();
'@
Mark @'
            var gen2 = GC.CollectionCount(2);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
                round();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
'@ @'
            var gen2 = GC.CollectionCount(2);
            castCache?.BeforeCounter();
            var before = GC.GetAllocatedBytesForCurrentThread();
            if (injectPositive)
                GC.KeepAlive(AllocateSuspensionControl());
            for (var i = 0; i < 10_000; i++)
                round();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            castCache?.AfterCounter(allocated);
'@
Mark @'
        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        return allocated;
'@ @'
        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        if (castCache is not null)
            ReadOwnershipProbeProcess.WriteLine(castCache.Receipt(positiveBytes));
        return allocated;
'@
Mark @'
        long positiveBytes;
        try
        {
            for (var i = 0; i < 1_000; i++)
                round();
'@ @'
        long positiveBytes;
        try
        {
            castCache?.ReadRegionState();
            if (castCache?.WarmBeforeReset != true)
                for (var i = 0; i < 1_000; i++)
                    round();
            castCache?.ReadWarmupState();
'@
[IO.File]::WriteAllText($p,$source)
Copy-Item -LiteralPath $Companion -Destination (Join-Path (Split-Path -Parent $p) 'ReadCastCacheAttribution.cs')
