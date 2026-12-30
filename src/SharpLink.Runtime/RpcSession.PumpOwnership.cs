namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // Teardown must join a constructor that passed its terminal check before shutdown.
    // Otherwise disposal can miss the new pump and dispose its cancellation source first.
    private SendPump? CapturePumpForStop()
    {
        lock (_pumpGate)
            return _pump;
    }

    private void InterruptCanceledPipeWrite()
    {
        // A native pipe write can need handle closure to finish even
        // after its cancellation token was signalled.
        if (_transport is StreamTransportConnection { Output: WindowsNamedPipeWriter pipe } &&
            pipe.CaptureCanceledPump(out var interruptWrite) is not null && interruptWrite)
            ObserveTransportDispose(StartTransportDispose());
    }

    // Permanent ceiling for a single ordinary frame, independent of momentary
    // occupancy. Reverse RPC enqueues the same encoded frame on both pumps.
    internal int NormalFramePayloadCapacity
    {
        get
        {
            var bytes = GetOrCreatePump().MaxNormalFrameBytes;
            if (ReverseTransport is { } reverse)
                bytes = Math.Min(bytes, reverse.Physical.GetOrCreatePump().MaxNormalFrameBytes);
            return Math.Min(NegotiatedMaxFramePayloadBytes, bytes - ProtocolV3Constants.HeaderBytes);
        }
    }

    private SendPump GetOrCreatePump()
    {
        var pump = Volatile.Read(ref _pump);
        if (pump is not null)
            return pump;

        lock (_pumpGate)
        {
            pump = _pump;
            if (pump is not null)
                return pump;
            if (Volatile.Read(ref _terminal) is not null)
                throw GetTerminalException();

            // A transport can call back into this session from its Output getter.
            // The publication lock is reentrant. A nested send may already have
            // started the pump, or a nested shutdown may have sealed the session.
            var output = Output;
            if (Volatile.Read(ref _terminal) is { } stopped)
                throw stopped.Exception;
            if (_pump is { } published)
                return published;

            var flushPolicyState = _compressionSendPolicyState.GetOrCreateSessionFlushPolicyState(
                _flushOptions,
                RuntimeContext.PerformanceProfile);
            pump = new SendPump(
                output,
                _transport is StreamTransportConnection { IsWindowsNamedPipe: true },
                flushPolicyState,
                RuntimeContext.FlowControl.MaxSendQueueBytes,
                RuntimeContext.TimeProvider,
                _lifetimeToken,
                ReturnBuffer,
                this);
            if (_transport is StreamTransportConnection { Output: WindowsNamedPipeWriter pipe })
                pipe.BindSendPump(_lifetimeToken, pump.Execution);
            Volatile.Write(ref _pump, pump);
            if (Volatile.Read(ref _terminal) is { } terminal)
            {
                pump.Stop();
                throw terminal.Exception;
            }
            return pump;
        }
    }

    private SendPump GetOrCreateActivePump()
    {
        if (Volatile.Read(ref _terminal) is { } terminal)
            throw terminal.Exception;
        return GetOrCreatePump();
    }

    private SendPump GetOrCreatePumpOrReturn(IRpcByteBufferWriter packet)
    {
        try
        {
            return GetOrCreateActivePump();
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(packet, failure);
            throw;
        }
    }
}
