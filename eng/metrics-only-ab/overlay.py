from pathlib import Path
import sys
root=Path(sys.argv[1])
p=root/"test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs"
s=p.read_text()
def sub(old,new):
    global s
    if s.count(old)!=1:
        raise RuntimeError(f"Expected one anchor: {old!r}, got {s.count(old)}")
    s=s.replace(old,new)
sub("using System.Diagnostics.Tracing;", "using System.Diagnostics.Tracing;\nusing System.Diagnostics;\nusing System.Diagnostics.Metrics;\nusing SharpLink.Abstractions;")
sub("private const int WarmupPerWorker = 4096;", "private const int WarmupPerWorker = 16384;")
sub("            var profile = options.Profile;", """            var meterMode = Environment.GetEnvironmentVariable("METER_AB_MODE") ?? "off";
            if (meterMode is not ("off" or "all"))
                throw new InvalidOperationException("Unknown Meter mode");
            using var meter = new MeterListener();
            if (meterMode == "all")
            {
                meter.InstrumentPublished = static (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter))
                        listener.EnableMeasurementEvents(instrument);
                };
                meter.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
                meter.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
                meter.Start();
            }
            if (SharpLinkTelemetry.ClientActivitySource.HasListeners() || SharpLinkTelemetry.ServerActivitySource.HasListeners())
                throw new InvalidOperationException("Tracing must be off");
            var profile = options.Profile;""")
sub("        var result = workers.RunWindow(perWorker, rpc);", """        var timeStart = Stopwatch.GetTimestamp();
        var result = workers.RunWindow(perWorker, rpc);
        var timeLogical = Stopwatch.GetTimestamp();""")
sub("        var drained = GC.GetTotalAllocatedBytes(precise: true);", """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var timeDrained = Stopwatch.GetTimestamp();""")
sub("            start, logical, drained, result.Error?.ToString(),", "            start, logical, drained, timeLogical-timeStart, timeDrained-timeStart, result.Error?.ToString(),")
sub('            "custom admission, interceptors, or listeners for RPC telemetry";', '            "custom admission, interceptors or tracing; Meter mode = " + (Environment.GetEnvironmentVariable("METER_AB_MODE") ?? "off");')
sub("long DrainedAllocatedBytes, string? WorkerError, bool Valid)", "long DrainedAllocatedBytes, long LogicalElapsedTicks, long DrainedElapsedTicks, string? WorkerError, bool Valid)")
sub("        public long LogicalBytes =>", """        public long TimestampFrequency => Stopwatch.Frequency;
        public double LogicalSeconds => (double)LogicalElapsedTicks / Stopwatch.Frequency;
        public double DrainedSeconds => (double)DrainedElapsedTicks / Stopwatch.Frequency;
        public double OperationsPerSecond => Completed / LogicalSeconds;
        public double AllocatedBytesPerOperation => (double)TotalBytes / Completed;
        public long LogicalBytes =>""")
p.write_text(s)
