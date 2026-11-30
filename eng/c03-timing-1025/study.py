"""Run only on a reserved Linux host. Install/build both verified arms first."""
import json,math,os,platform,statistics as st,subprocess,sys
from pathlib import Path
A_SHA='008489317b8e1744440845c32dc329176043d140'
B_SHA='bc87dfe2038f9b21f9eef45caf12c920247b728a'
B_TREE='aac6b6a838166d5a833154f36c3a702b7c614be8'
KEYS=('qps','p99Us','cpuUsPerRpc')
APP='test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll'
def med(ds,k): return st.median(d[k] for d in ds)
def check_receipt(d,p,c,seconds):
    n=d['n']; people=d['perWorker']
    assert d['receipt']=='PASS' and d['profile']==p and d['concurrency']==c
    assert d['sampleSeconds']==seconds and seconds*.99<=d['wall']<=seconds+5
    assert len(people)==c and min(people)>0 and sum(people)==n==d['histogramCount']
    count=d['counts']; r=n if p=='pending' else 0
    assert [count.get(k) for k in ('Calls','Registered','Published','Consumed')]==[n,r,r,r],count
    v=d['drain']; truth=('SameConnection','ClientSendIdle','ServerSendIdle')
    zeros=('LogicalCalls','PendingCalls','ClientReservations','ClientSendBytes','GlobalServerCalls','PendingServerAdmissions','ServerConnectionCalls','ServerCancellations','ServerSendBytes')
    assert all(v[k] is True for k in truth) and all(v[k]==0 for k in zeros),v
    assert all(math.isfinite(d[k]) and d[k]>0 for k in KEYS)
def aa(d):
    # Compare blocked baseline groups A1/A2/A2/A1, not sequential unrelated baselines.
    gap={k:100*(med(d[1:3],k)/med([d[0],d[3]],k)-1) for k in KEYS}
    neighboring=[{k:100*(d[b][k]/d[a][k]-1) for k in KEYS} for a,b in ((0,1),(3,2))]
    eligible=max(map(abs,gap.values()))<=2 and all(abs(v)<=2 for pair in neighboring for v in pair.values())
    return eligible,{"blockedBaseline":gap,"neighboring":neighboring}
def ab(d):
    signs='ABBABAAB'; pairs=[(r[1],r[0]) if signs[i]=='B' else (r[0],r[1]) for i,r in [(i,d[i:i+2]) for i in range(0,8,2)]]
    deltas={k:[100*(b[k]/a[k]-1) for a,b in pairs] for k in KEYS}
    signed={k:st.median(v)*(-1 if k=='qps' else 1) for k,v in deltas.items()}
    consistency={k:sum(x*(-1 if k=='qps' else 1)>2 for x in v) for k,v in deltas.items()}
    return not any(x>2 for x in signed.values()) and not any(x>2 for x in consistency.values()),deltas
def git(p,key): return subprocess.check_output(['git','-C',str(p),'rev-parse',key],text=True).strip()
def run(a,b,out):
    arms={'A':Path(a).resolve(),'B':Path(b).resolve()}; out=Path(out).resolve(); out.mkdir(parents=True,exist_ok=True)
    assert (git(arms['A'],'HEAD'),git(arms['B'],'HEAD'),git(arms['B'],'HEAD^{tree}'))==(A_SHA,B_SHA,B_TREE)
    cores=sorted(os.sched_getaffinity(0))[:4]; assert len(cores)>=2
    os.sched_setaffinity(0,cores)
    env=os.environ|{'DOTNET_TieredCompilation':'0','DOTNET_PROCESSOR_COUNT':str(len(cores)),'DOTNET_CLI_TELEMETRY_OPTOUT':'1'}
    score={'base':A_SHA,'head':B_SHA,'tree':B_TREE,'affinity':cores,'platform':platform.platform(),'cells':{}}
    def sample(label,arm,p,c,w,t):
        path=out/f'{label}.json'; assert not path.exists(),path
        subprocess.run(['dotnet',str(arms[arm]/APP),'--c03-timing',p,str(c),str(w),str(t),str(path)],check=True,env=env,timeout=w+t+75)
        d=json.loads(path.read_text()); check_receipt(d,p,c,t); return d
    for arm in 'AB': sample(f'sync-control-c1-{arm}',arm,'sync',1,2,2)
    for c in (1,8):
        rows=[sample(f'aa-c{c}-{i}-A','A','pending',c,15,25) for i in range(4)]
        good,gap=aa(rows); score['cells'][c]={'aaPassed':good,'baselineGapPct':gap}
    for c,data in score['cells'].items():
        if not data['aaPassed']:
            data['status']='INCONCLUSIVE_AA'; continue
        rows=[sample(f'ab-c{c}-{i}-{arm}',arm,'pending',c,15,25) for i,arm in enumerate('ABBABAAB')]
        good,deltas=ab(rows)
        data.update(status='PASS' if good else 'HOLD',pairedDeltaPct=deltas,
                    medians={k:{s:med([r for d,r in zip('ABBABAAB',rows) if d==s],k) for s in 'AB'} for k in KEYS})
    score['status']='PASS' if all(x['status']=='PASS' for x in score['cells'].values()) else 'HOLD'
    (out/'score.json').write_text(json.dumps(score,indent=2));print(json.dumps(score,indent=2),flush=True)
    return score['status']=='PASS'
if __name__=='__main__': sys.exit(0 if run(*sys.argv[1:]) else 3)
