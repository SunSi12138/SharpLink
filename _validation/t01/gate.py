"""Independent qualification per cell. Raw JSON is authoritative; this never picks favorable runs."""
import json
import math
import statistics
import sys
from pathlib import Path

phase, folder, base, head = sys.argv[1:]
r = Path(folder)
def checked(condition, why):
    if not condition:
        raise RuntimeError(why)
def pairs(phase):
    result = []
    for i in range(1, (2 if phase == 'aa' else 4) + 1):
        revisions = ('A','A') if phase == 'aa' else ('A','B') if i % 2 else ('B','A')
        vals = []
        for j, v in enumerate(revisions, start=1):
            pref=f'{phase}-{i}-{j}-{v}'
            x={}
            def load(suffix): return json.loads((r/f'{pref}-{suffix}.json').read_text())
            for t in ['false','true']:
                a=load(f'alloc-{t}')
                checked(a['mode']=='native' and a['tokenEnabled']==(t=='true') and a['n']==a['pending']==a['consumed']==40000 and a['warm']==12000 and a['processBytes'] >= 0, pref+' allocation census')
                x['allocation.'+t]=a['processBytes']/a['pending']
            m=load('macro')
            checked(m['SourceCommit']==(base if v=='A' else head), pref+' revision')
            cfg=m['Configuration']
            checked(cfg['MinConnections']==cfg['MaxConnections']==1, pref+' connection count')
            checked(len(m['Results'])==2 and {row['Concurrency'] for row in m['Results']}=={1,8}, pref+' stage census')
            for row in m['Results']:
                op=row['Success']
                checked(row['Operation']=='add' and row['Failure']==row['TailObserverFailure']==0 and op>0 and row['FormalComparable'] and row['RecorderMode']=='formal', pref+' stage health')
                checked(op==row['OperationsStartedDuringMeasurement']==row['OperationsCompleted']==row['SampleCount'] and op<=row['MaximumSampleCapacity'], pref+' drain/sample counts')
                cy='c'+str(row['Concurrency'])+'.'
                for metric,num in [('qps',row['Qps']),('p99us',row['P99Us']),('cpu-us/op',row['Evidence']['CpuMilliseconds']*1000/op)]:
                    checked(num>0 and math.isfinite(num), pref+' '+metric); x[cy+metric]=num
            vals.append(x)
        if revisions==('B','A'): vals.reverse()
        result.append(vals)
    return result
aa=pairs('aa')
ab=pairs('ab') if phase=='ab' else []
raw={}
for key in aa[0][0]:
    is_alloc=key.startswith('allocation.')
    metric=key.split('.')[-1]
    noise=0.03 if is_alloc else 0.10 if metric=='p99us' else 0.05
    drift=[abs(b[key]/a[key]-1) for a,b in aa]
    passedAA=all(v<=noise for v in drift)
    item={'AAdriftPct':[round(v*100,4) for v in drift], 'qualifiedAA':passedAA}
    if ab:
        if is_alloc:
            gains=[a[key]-b[key] for a,b in ab]
            good=all(g>=64 for g in gains)
            item.update(savingsBytesPerPendingRead=gains,baselineMean=statistics.mean(a[key] for a,b in ab),candidateMean=statistics.mean(b[key] for a,b in ab))
        else:
            ratios=[b[key]/a[key] for a,b in ab]
            median=statistics.median(ratios)
            if metric=='qps': good=median>=0.97 and sum(v>=0.95 for v in ratios)>=3
            elif metric=='p99us': good=median<=1.05 and sum(v<=1.10 for v in ratios)>=3
            else: good=median<=1.03 and sum(v<=1.05 for v in ratios)>=3
            item.update(pairedDeltaPct=[round((v-1)*100,4) for v in ratios],medianDeltaPct=round((median-1)*100,4))
        item['decision']='UNQUALIFIED_AA' if not passedAA else 'PASS' if good else 'BLOCK'
    raw[key]=item
print(json.dumps(raw,indent=2))
# Always collect the predeclared A/B block even if a separate timing cell's A/A drifts.
if ab and any(x['decision']!='PASS' for x in raw.values()):
    sys.exit(1)
