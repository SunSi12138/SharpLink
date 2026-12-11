import argparse
from pathlib import Path
import subprocess

p=argparse.ArgumentParser()
p.add_argument("tree",type=Path)
p.add_argument("shape",choices=("current","retry","current-probe","retry-probe"))
p.add_argument("--root",type=Path,required=True)
args=p.parse_args()
benchmark=args.tree/"test/SharpLink.Benchmarks/Program.cs"
client=args.tree/"src/SharpLink.Client"
pool=client/"SharpLinkClient.RetryAttemptOutcomes.cs"
# The pool remains private in production. Grant only the temporary benchmark assembly
# access to the isolated partial probe; no app/project file is committed.
project=client/"SharpLink.Client.csproj"
prj=project.read_text()
marker='<InternalsVisibleTo Include="SharpLink.UnitTests" />'
assert prj.count(marker)==1
project.write_text(prj.replace(marker,marker+'\n      <InternalsVisibleTo Include="SharpLink.Benchmarks" />'))
if args.shape.endswith("-probe"):
    s=pool.read_text()
    def replace(old,new):
        global s
        assert s.count(old)==1, (args.shape,old)
        s=s.replace(old,new)
    def before_fallback(indent,increment):
        return f"{indent}{{\n{indent}    {increment}\n{indent}    return new AttemptOutcomeState(client, method);\n{indent}}}"
    a="            if (available == 0)\n                return new AttemptOutcomeState(client, method);"
    replace(a,"            if (available == 0)\n"+before_fallback("            ","++s_observerProbeEmpty;"))
    if args.shape=="current-probe":
        old="""            if (Interlocked.CompareExchange(ref _free, available & ~flag, available) != available)
                return new AttemptOutcomeState(client, method);"""
        replace(old,"""            var actual = Interlocked.CompareExchange(ref _free, available & ~flag, available);
            if (actual != available)
            {
                if (actual == 0) ++s_observerProbeCollisionFull;
                else ++s_observerProbeCollisionOpen;
                return new AttemptOutcomeState(client, method);
            }""")
    else:
        old="                if (observed == 0)\n                    return new AttemptOutcomeState(client, method);"
        replace(old,"                if (observed == 0)\n"+before_fallback("                ","++s_observerProbeCollisionFull;"))
        old="""                if (Interlocked.CompareExchange(ref _free, observed & ~flag, observed) != observed)
                    return new AttemptOutcomeState(client, method);"""
        replace(old,"""                var actual = Interlocked.CompareExchange(ref _free, observed & ~flag, observed);
                if (actual != observed)
                {
                    if (actual == 0) ++s_observerProbeCollisionFull;
                    else ++s_observerProbeCollisionOpen;
                    return new AttemptOutcomeState(client, method);
                }
                ++s_observerProbeRetryWon;""")
    pool.write_text(s)
source=(args.root/"ObserverPoolLocal.cs.in").read_text()
needle="REPLACE_POOL_METHOD"
assert source.count(needle)==1
(client/"TemporaryObserverPoolLocal.cs").write_text(source.replace(needle,"RentRetryAttemptOutcome"))
original=benchmark.read_text()
start="public static async Task Main(string[] args)\n    {"
assert original.count(start)==1
benchmark.write_text(original.replace(start,start+"""
        if (args is ["--observer-pool-local", var scenario, var iterations])
        {
            await global::SharpLink.Client.SharpLinkClient.RunObserverPoolLocalProbe(scenario, int.Parse(iterations));
            return;
        }
"""))
print("assembled",args.shape,subprocess.check_output(["git","rev-parse","HEAD"],cwd=args.tree,text=True).strip())
