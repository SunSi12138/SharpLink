param([Parameter(Mandatory)][string]$Checkout,[Parameter(Mandatory)][string]$Companion,[switch]$SharedBackedge)
$ErrorActionPreference='Stop'
$p=Join-Path $Checkout 'test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs'
$source=[IO.File]::ReadAllText($p).Replace([string][char]13,'')
function Mark([string]$a,[string]$b){
    $a=$a.Replace([string][char]13,'')
    $b=$b.Replace([string][char]13,'')
    if([regex]::Matches($script:source,[regex]::Escape($a)).Count -ne 1){throw "Reader fixture marker not unique: $a"}
    $script:source=$script:source.Replace($a,$b)
}
if ($SharedBackedge) {
# In both arms setup ends after 1,000 real operations. The first loop
# backedge in A is distinct from its measured one. B keeps the same
# invocation/backedge and starts the same no-GC raw window at the boundary.
Mark @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        Ensure(GC.TryStartNoGCRegion(32L * 1024 * 1024),
            "the controlled allocation fixture must acquire a no-GC region");

        const int warmupIterations = 1_000;
'@ @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        var castCache = ReadCastCacheAttribution.FromEnvironment()
            ?? throw new InvalidOperationException("The exact comparison requires the diagnostics child.");
        if (!castCache.WarmBeforeReset)
            throw new InvalidOperationException("Both comparison arms reset only after the same 1,000 reads.");
        var injectPositive = Environment.GetEnvironmentVariable("SHARPLINK_READ_SHARED_BACKEDGE_POSITIVE") == "1";
        var regionStarted = false;

        const int warmupIterations = 1_000;
'@
Mark @'
                if (i == warmupIterations)
                {
                    // Optional evidence only.
'@ @'
                if (i == warmupIterations)
                {
                    castCache.ArmUnload();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                    castCache.ObserveFinalGc();
                    Ensure(GC.TryStartNoGCRegion(32L * 1024 * 1024),
                        "the controlled allocation fixture must acquire a no-GC region");
                    regionStarted = true;
                    castCache.ReadRegionState();
                    castCache.ReadWarmupState();

                    // Optional evidence only.
'@
Mark @'
                    gen2 = GC.CollectionCount(2);
                    before = GC.GetAllocatedBytesForCurrentThread();
                }

                round();
'@ @'
                    gen2 = GC.CollectionCount(2);
                    castCache.BeforeCounter();
                    before = GC.GetAllocatedBytesForCurrentThread();
                    if (injectPositive)
                        GC.KeepAlive(AllocateSuspensionControl());
                }

                round();
'@
Mark @'
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (markers is not null)
'@ @'
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            castCache.AfterCounter(allocated);
            if (markers is not null)
'@
Mark @'
            GC.EndNoGCRegion();
'@ @'
            if (regionStarted)
                GC.EndNoGCRegion();
'@
} else {
Mark @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
'@ @'
        var markers = diagnostic ? ReadAllocationDiagnostic.Log : null;
        var castCache = ReadCastCacheAttribution.FromEnvironment();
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
            if (castCache?.InjectPositive == true)
                GC.KeepAlive(AllocateSuspensionControl());
            for (var i = 0; i < 10_000; i++)
                round();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            castCache?.AfterCounter(allocated);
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
}
Mark @'
        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        return allocated;
'@ @'
        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        if (castCache is not null)
            ReadOwnershipProbeProcess.WriteLine(castCache.Receipt(positiveBytes));
        return allocated;
'@
[IO.File]::WriteAllText($p,$source)
Copy-Item -LiteralPath $Companion -Destination (Join-Path (Split-Path -Parent $p) 'ReadCastCacheAttribution.cs')
