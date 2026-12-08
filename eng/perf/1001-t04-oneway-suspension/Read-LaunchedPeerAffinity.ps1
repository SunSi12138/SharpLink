function Read-LaunchedPeerAffinity($Peer,[uint64]$ExpectedMask) {
    # WindowsPerfNative verifies the OS mask before resume. Its returned object
    # owns the native handle and only exposes Pid, not Process.ProcessorAffinity.
    $peerId=[int]$Peer.Pid
    if($peerId -le 0){throw 'Launcher did not return a positive process ID'}
    $live=Get-Process -Id $peerId -ErrorAction Stop
    try{
        $raw=$live.ProcessorAffinity
        if($null -eq $raw){throw "No effective affinity for PID $peerId"}
        $actual=[uint64]$raw.ToInt64()
        if($actual -ne $ExpectedMask){
            throw ('PID {0} affinity expected {1:X} but observed {2:X}' -f $peerId,$ExpectedMask,$actual)
        }
        @{PID=$peerId;Mask=$actual}
    }finally{$live.Dispose()}
}
