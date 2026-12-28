using System.Runtime.InteropServices;

namespace SharpLink.Transport.Quic.Tests;

// Linux probe only. One process runs a single transport and no unrelated
// connections. Sample MsQuic's documented process counters at the two edges
// of the workload, without inspecting managed private fields or connection handles.
internal sealed record ProbeQuicCounters(long SuspectedLostPackets, long DroppedPackets,
    long ReceivedDatagrams, long SentDatagrams, long ReceiveEvents, long SendCalls,
    long ApplicationSentBytes, long ApplicationReceivedBytes, long QueuedConnectionOperations)
{
    internal static ProbeQuicCounters? Capture()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("SHARPLINK_QUIC_COUNTERS") != "1")
            return null;

        // Version 2 of msquic.h fixes the function table prefix. GetParam is
        // the fifth entry. Only read the documented, stable prefix of
        // QUIC_PERFORMANCE_COUNTERS, without the optional preview counters.
        var library = NativeLibrary.Load("libmsquic.so.2", typeof(QuicConnection).Assembly,
            DllImportSearchPath.SafeDirectories);
        try
        {
            var open = Marshal.GetDelegateForFunctionPointer<Open>(NativeLibrary.GetExport(library, "MsQuicOpenVersion"));
            var close = Marshal.GetDelegateForFunctionPointer<Close>(NativeLibrary.GetExport(library, "MsQuicClose"));
            if (open(2, out var api) != 0 || api == 0)
                throw new InvalidOperationException("Unable to open the MsQuic v2 API.");
            try
            {
                var get = Marshal.GetDelegateForFunctionPointer<GetParam>(Marshal.ReadIntPtr(api, 4 * IntPtr.Size));
                const uint globalPerfCounters = 0x01000003;
                const int count = 23;
                var values = new long[count];
                var length = (uint)(count * sizeof(long));
                var buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    if (get(0, globalPerfCounters, ref length, buffer) != 0 || length != count * sizeof(long))
                        throw new InvalidOperationException("Incomplete MsQuic performance counters.");
                    Marshal.Copy(buffer, values, 0, count);
                }
                finally { Marshal.FreeHGlobal(buffer); }

                return new(values[9], values[10], values[12], values[13], values[16],
                    values[17], values[18], values[19], values[22]);
            }
            finally { close(api); }
        }
        finally { NativeLibrary.Free(library); }
    }

    internal ProbeQuicCounters Delta()
    {
        var end = Capture() ?? throw new InvalidOperationException("Missing final MsQuic counters.");
        return new(end.SuspectedLostPackets - SuspectedLostPackets, end.DroppedPackets - DroppedPackets,
            end.ReceivedDatagrams - ReceivedDatagrams, end.SentDatagrams - SentDatagrams,
            end.ReceiveEvents - ReceiveEvents, end.SendCalls - SendCalls,
            end.ApplicationSentBytes - ApplicationSentBytes, end.ApplicationReceivedBytes - ApplicationReceivedBytes,
            end.QueuedConnectionOperations - QueuedConnectionOperations);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Open(uint version, out nint api);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Close(nint api);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetParam(nint handle, uint parameter, ref uint bytes, nint buffer);
}
