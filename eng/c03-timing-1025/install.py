from pathlib import Path
import shutil,sys
repo=Path(sys.argv[1]); bench=repo/'test/SharpLink.Benchmarks'; p=bench/'Program.cs'
s=p.read_text(); key='public static async Task Main(string[] args)\n    {'
assert key in s and 'C03Timing' not in s, p
p.write_text(s.replace(key,key+'\n        if (args.Length > 0 && args[0] == "--c03-timing") { await C03Timing.RunAsync(args[1..]); return; }',1))
shutil.copy2(Path(__file__).with_name('C03Timing.cs'),bench/'C03Timing.cs')
