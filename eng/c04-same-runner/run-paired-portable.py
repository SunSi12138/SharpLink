#!/usr/bin/env python3
"""One host, sequential fresh processes; baseline must pass A/A before A/B."""
import collections, csv, hashlib, json, os, pathlib, platform, random, statistics, subprocess, sys

if len(sys.argv) != 5:
    raise SystemExit("usage: run-paired.py <dotnet> <A C04.dll> <B C04.dll> <output-dir>")
dotnet, baseline, candidate, output = sys.argv[1:]
env = dict(os.environ)
env.update(DOTNET_TieredCompilation="0", DOTNET_PROCESSOR_COUNT="4", DOTNET_gcServer="0")
out = pathlib.Path(output)
out.mkdir(parents=True, exist_ok=True)
# Duration scales with shape; same sizes, instrumentation and configs across arms.
shapes = {1: (15000, 60000), 8: (4000, 15000)}
rows = []
measures = ["ops_s", "p99_us", "b_op"]
metadata = dict(platform=platform.platform(), affinity=sorted(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else None,
                dotnet=subprocess.check_output([dotnet, "--info"], env=env, text=True),
                environment={k: env[k] for k in ("DOTNET_TieredCompilation", "DOTNET_PROCESSOR_COUNT", "DOTNET_gcServer")},
                artifacts={k: hashlib.sha256(pathlib.Path(v).read_bytes()).hexdigest() for k,v in {"A": baseline, "B": candidate}.items()},
                shapes=shapes, seed=100104)
(out / "metadata.json").write_text(json.dumps(metadata, indent=2)+"\n")

def run(assembly, *args):
    p = subprocess.run([dotnet, assembly, *map(str,args)], text=True, encoding="utf-8",
                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env, timeout=110)
    if p.returncode:
        raise RuntimeError(p.stdout)
    return p.stdout.strip()

raw = out / "raw.csv"
report = out / "summary.txt"
def say(line):
    with report.open("a") as f:
        print(line, file=f)
    print(line, flush=True)

for name, path in (("A", baseline), ("B", candidate)):
    checked = run(path, "--check")
    (out / f"{name}-check.log").write_text(checked+"\n")
    say(f"{name}: {checked}")

def record(stage, workers, pair, order, arm, path):
    warm, count = shapes[workers]
    vals = {}
    for field in run(path, workers, warm, count).splitlines()[-1].split():
        key, value = field.split("=", 1)
        vals[key] = float(value)
    if vals["n"] != workers * count or vals["pending"] / vals["n"] < .99:
        raise RuntimeError("not enough actual suspended completed RPCs: "+str(vals))
    row = dict(stage=stage, pair=pair, order=order, arm=arm, **vals)
    with raw.open("a", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(row.keys()))
        if not raw.exists() or raw.stat().st_size == 0:
            w.writeheader()
        w.writerow(row)
    rows.append(row)
    say(f"{stage} c={workers} pair={pair} order={order} arm={arm} throughput={vals['ops_s']:.0f} p99={vals['p99_us']:.2f}us B/op={vals['b_op']:.2f}")

def deltas(stage, workers):
    pair_map = collections.defaultdict(dict)
    for r in rows:
        if r["stage"] == stage and r["workers"] == workers:
            pair_map[r["pair"]][r["arm"]] = r
    return {key: [100*(a["B" if stage=="AB" else "A1"][key]/a["A" if stage=="AB" else "A0"][key]-1)
                  for a in pair_map.values()] for key in measures[:2]} | {
                    "b_op": [a["B" if stage=="AB" else "A1"]["b_op"]-a["A" if stage=="AB" else "A0"]["b_op"]
                             for a in pair_map.values()] }

def describe(kind, vals, stage, workers):
    say(f"{stage} c={workers} {kind} paired deltas: median={statistics.median(vals):+.3f} "
        f"range=[{min(vals):+.3f}, {max(vals):+.3f}] values={','.join(f'{v:+.3f}' for v in vals)} "
        f"({'B/op' if kind=='b_op' else '%'})")

def pass_aa(workers):
    v = deltas("AA",workers)
    limits = {"ops_s": (3, 7), "p99_us": (8,18), "b_op": (4,8)}
    for key, vals in v.items():
        describe(key,vals,"AA",workers)
    return all(statistics.median(map(abs,v[key])) <= median and sum(abs(x)<=pair for x in v[key]) >= 4
               for key, (median,pair) in limits.items())

rng = random.Random(100104)
passing = set()
for pair in range(1,6):
    cells=list(shapes)
    rng.shuffle(cells)
    for c in cells:
        order=["A0","A1"] if (pair+c)%2 else ["A1","A0"]
        for pos, arm in enumerate(order,1):
            record("AA",c,pair,pos,arm,baseline)
for c in shapes:
    if pass_aa(c):
        passing.add(c)
    say(f"AA c={c}: {'PASS' if c in passing else 'FAIL'}")
if len(passing) != len(shapes):
    say("At least one shape fails its A/A gate; no A/B claim will be generated for failed shapes.")
for pair in range(1,8):
    cells=sorted(passing)
    rng.shuffle(cells)
    for c in cells:
        order=[("A",baseline),("B",candidate)] if (pair+c)%2 else [("B",candidate),("A",baseline)]
        for pos,(arm,path) in enumerate(order,1):
            record("AB",c,pair,pos,arm,path)
for c in sorted(passing):
    v = deltas("AB",c)
    for key, vals in v.items():
        describe(key,vals,"AB",c)
    wins_throughput=sum(x>=-3 for x in v["ops_s"])
    wins_tail=sum(x<=5 for x in v["p99_us"])
    wins_alloc=sum(x<=-15 for x in v["b_op"])
    say(f"AB c={c}: noninferiority (-3% throughput / +5% p99) needs 6/7 paired passes per metric: "
        f"throughput={wins_throughput}/7; p99={wins_tail}/7. "
        f"Allocation benefit at least 15 B/op={wins_alloc}/7.")
