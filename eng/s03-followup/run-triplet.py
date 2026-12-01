import gzip, hashlib, json, math, os, pathlib, platform, statistics, struct, subprocess, time
from collections import defaultdict

root = pathlib.Path(os.environ['S03_WORK']).resolve()
dotnet = pathlib.Path(os.environ['S03_DOTNET']).resolve()
out = pathlib.Path(os.environ['S03_OUTPUT']).resolve()
out.mkdir(parents=True, exist_ok=True)
warm, duration = 5, 9
arms = ('dev','shared','reused')
aa = [('dev','dev')]*3
orders = [('dev','shared','reused'),('reused','shared','dev'),('shared','reused','dev'),('dev','reused','shared'),('reused','dev','shared'),('shared','dev','reused')]
metrics = ('ops_s','p99_us','cpu_ns_op','b_item')
affinity = sorted(os.sched_getaffinity(0))[:4] if hasattr(os, 'sched_getaffinity') else None
env = dict(os.environ, DOTNET_TieredCompilation='0', DOTNET_PROCESSOR_COUNT='4', DOTNET_gcServer='0',
           DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_ROOT=str(dotnet.parent))
if affinity is not None:
    if len(affinity) != 4: raise RuntimeError('Need a common four-CPU affinity')
    os.sched_setaffinity(0, affinity)
apps = {a: root/f'sdk11-{a}-app/bin/Release/net10.0/SharpLink.Benchmarks.dll' for a in arms}
hashes = {a:{p.name:hashlib.sha256(p.read_bytes()).hexdigest() for p in apps[a].parent.iterdir() if p.is_file()} for a in arms}
meta = dict(platform=platform.platform(), affinity=affinity, warm=warm, seconds=duration, orders=orders, aa=aa,
            sdk='11.0.100', runtime='10.0.15', base='13edd8492ddae43e7840b6800679efa51d18e1f6',
            local_base_tree='2337ce9df5a497e88028523f2dd1fb6ab420fadc', state='short exploratory same-runner, not formal Windows gate',
            env={k:env[k] for k in ('DOTNET_TieredCompilation','DOTNET_PROCESSOR_COUNT','DOTNET_gcServer')}, hashes=hashes)
(out/'manifest.json').write_text(json.dumps(meta,indent=2)+'\n')

def measure(cell, stage, block, j, arm, workers, items, count=False, mode='pending-timed'):
    name=f'{cell}-{stage}-{block}-{j}-{arm}'
    w,s=(1,1) if count else (warm,duration)
    latency=out/f'{name}.latency.gz'
    cmd=[str(dotnet),'--fx-version','10.0.15',str(apps[arm]),mode,str(workers),str(w),str(s),
         'count' if count else 'plain',str(latency),str(items),str(items if arm=='dev' else 1)]
    row=dict(cell=cell,stage=stage,block=block,position=j,arm=arm,cmd=cmd)
    try:
        r=subprocess.run(cmd,env=env,capture_output=True,timeout=w+s+45)
        (out/f'{name}.out').write_bytes(r.stdout); (out/f'{name}.err').write_bytes(r.stderr)
        if r.returncode: raise RuntimeError(f'{name}: exit {r.returncode}, {r.stderr[-1500:]!r}')
        k=json.loads(r.stdout)
        for key, seconds in (('warm',w),('run',s)):
            v=k[key]
            assert v['ElapsedSeconds']>=seconds and 0<=v['DrainUs']<2_000_000
            assert v['Streams']==v['Calls']==v['Disposed']==sum(v['PerWorker']) and v['Streams']>=(1 if count else 128)
            assert v['Pending']==(0 if mode=='sync-timed' else v['Streams']*items)
        assert k['runtime']=='10.0.15' and k['items']==items and k['workers']==workers
        assert all(math.isfinite(k[f]) and k[f]>0 for f in metrics)
        raw=gzip.decompress(latency.read_bytes())
        freq,n=struct.unpack_from('<qi',raw)
        vals=sorted(v[0] for v in struct.iter_unpack('<q',raw[12:]))
        assert n==len(vals)==k['run']['Streams'] and freq>0 and vals[0]>0
        assert math.isclose(vals[math.ceil(.99*n)-1]*1e6/freq,k['p99_us'],rel_tol=1e-12)
        row['raw']=k
        return k
    except BaseException as e:
        row['error']=repr(e)
        raise
    finally:
        with (out/'rows.jsonl').open('a') as f: f.write(json.dumps(row,allow_nan=False)+'\n')
        print(name, 'ok' if 'raw' in row else row.get('error'),flush=True)

def delta(a,b):
    return {m: b[m]-a[m] if m=='b_item' else 100*(b[m]/a[m]-1) for m in metrics}

def summaries(rows):
    return {m:{'median':statistics.median(x[m] for x in rows),'min':min(x[m] for x in rows),'max':max(x[m] for x in rows)} for m in metrics}

result={}
try:
    time.sleep(7)
    for workers,items in [(8,32),(1,1)]:
        cell=f'c{workers}-items{items}'
        for j,a in enumerate(arms): measure(cell,'check',0,j,a,workers,items,True)
        for mode in ('sync-timed','pending-untimed'):
            for j,a in enumerate(arms): measure(cell,mode,0,j,a,workers,items,True,mode)
        baseline=[]
        for k,order in enumerate(aa):
            x=[measure(cell,'AA',k,j,a,workers,items) for j,a in enumerate(order)]
            baseline.append(delta(*x))
        compare=defaultdict(list)
        for k,order in enumerate(orders):
            v={a:measure(cell,'triplet',k,j,a,workers,items) for j,a in enumerate(order)}
            for a,b in [('dev','shared'),('shared','reused'),('dev','reused')]:
                compare[f'{a}->{b}'].append(delta(v[a],v[b]))
        result[cell]={'aa':summaries(baseline),'a_a_absolute_median':{m:statistics.median(abs(x[m]) for x in baseline) for m in metrics},
                      'deltas':{k:summaries(v) for k,v in compare.items()}}
        (out/'summary.json').write_text(json.dumps(result,indent=2)+'\n')
    (out/'done').touch()
except BaseException as e:
    (out/'failed').write_text(repr(e)+'\n')
    raise
