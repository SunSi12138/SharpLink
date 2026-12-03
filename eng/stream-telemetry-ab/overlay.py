from pathlib import Path
import sys
root=Path(sys.argv[1])
p=root/"test/SharpLink.Benchmarks/Program.cs"
s=p.read_text()
anchor="        if (args.Length > 0 && string.Equals(\n"
assert anchor in s
s=s.replace(anchor, """        if (args.Length == 2 && args[0] == "--stream-telemetry-ab")
        {
            StreamTelemetryProbe.Run(bool.Parse(args[1]), repetitions: 5, streams: 16384);
            return;
        }
""" + anchor,1)
p.write_text(s)
