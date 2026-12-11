import argparse
from pathlib import Path
import subprocess

p=argparse.ArgumentParser()
p.add_argument("tree",type=Path)
p.add_argument("shape",choices=("scan","bitmap","bitmap-probe"))
p.add_argument("--old-scan",required=True)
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
control=Path("src/SharpLink.Client/SharpLinkClient.RetryAttemptOutcomes.cs")
if args.shape=="scan":
    common_attempts=(client/"SharpLinkClient.Attempts.cs").read_bytes()
    old_attempts=subprocess.check_output(["git","show",args.old_scan+":src/SharpLink.Client/SharpLinkClient.Attempts.cs"],cwd=args.tree)
    assert common_attempts==old_attempts, "old and current observer state differ outside rent implementation"
    old=subprocess.check_output(["git","show",args.old_scan+":"+str(control)],cwd=args.tree)
    assert b"SingleAttemptProbeLimit = 12;" in old
    pool.write_bytes(old)
elif args.shape=="bitmap-probe":
    s=pool.read_text()
    a="""            if (available == 0)
                return new AttemptOutcomeState(client, method);"""
    b="""            if (available == 0)
            {
                ++s_observerProbeEmpty;
                return new AttemptOutcomeState(client, method);
            }"""
    c="""            if (Interlocked.CompareExchange(ref _free, available & ~flag, available) != available)
                return new AttemptOutcomeState(client, method);"""
    d="""            var rendezvous = s_observerProbeClaimBarrier;
            if (rendezvous is not null && !rendezvous.SignalAndWait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("Forced observer pool collision.");
            var observed = Interlocked.CompareExchange(ref _free, available & ~flag, available);
            if (observed != available)
            {
                if (observed == 0)
                    ++s_observerProbeCollisionFull;
                else
                {
                    ++s_observerProbeCollisionOpen;
                    if (rendezvous is not null)
                        Interlocked.Increment(ref s_observerProbeMissWhileOpen);
                }
                return new AttemptOutcomeState(client, method);
            }"""
    assert s.count(a)==1 and s.count(c)==1
    pool.write_text(s.replace(a,b).replace(c,d))
source=(args.root/"ObserverPoolLocal.cs.in").read_text()
needle="REPLACE_POOL_METHOD"
assert source.count(needle)==1
(client/"TemporaryObserverPoolLocal.cs").write_text(source.replace(needle,"RentSingleAttemptOutcome" if args.shape=="scan" else "RentRetryAttemptOutcome"))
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
