"""Diagnostic data only. No cross-job ratios or performance thresholds."""
import hashlib, json, os, subprocess as sp, sys, time
from pathlib import Path as P
from itertools import product
pins = {'A': ('4f9295ffb37ce68985051c11bfd9afc0e23166f3','20502eb7f809c5301c43121aaa12ddc1a0926139'),
        'B': ('9b081c916e062c252767a556a8eda52b38ed8913','aab7f515a970d9ce3c137ebf7dd3d7c8b9ae3d06')}
def check(ok, reason):
    if not ok:
        raise ValueError(reason)
def rows(rt,tr,pool):
    check(rt in ('jit','aot') and tr in ('tcp','sharedmemory') and pool in ('1','4'),'unsupported job')
    shapes = [('empty' if p==0 else 'echo',p,c) for p,c in product([0,256,65536],[1,32])]
    shapes.extend([('yield',0,32),('delay',0,32),('oneway',0,1),('duplex',256,32)])
    for i,(op,p,c) in enumerate(shapes):
        for r in range(3):
            order = 'AB' if (i+r+(rt=='jit')+(tr=='tcp')+(pool=='1'))%2==0 else 'BA'
            for arm in order:
                yield dict(op=op,payload=p,concurrency=c,round=r+1,order=order,arm=arm,runtime=rt,transport=tr,pool=pool)
def valid(d,x):
    check(d['SourceCommit']==pins[x['arm']][0] and d['Runtime']=='.NET 10.0.16','source/runtime')
    z,=d['Results']
    cfg=d['Configuration']
    check(z['Operation']==x['op'] and z['Concurrency']==x['concurrency']==z['WorkerCount'],'shape')
    check(cfg['Transport']=={'tcp':0,'sharedmemory':4}[x['transport']] and cfg['PerformanceProfile']==0 and cfg['Mode']==0 and cfg['MaxSendQueueBytes']==67108864,'transport or settings')
    check(cfg['MinConnections']==1 and cfg['MaxConnections']==int(x['pool']) and
          cfg['StreamSize' if x['op']=='duplex' else 'PayloadSize']==x['payload'],'config')
    check(z['Failure']==0 and z['Success']>0 and z['Success']==z['OperationsCompleted']==z['OperationsStartedDuringMeasurement']==z['SampleCount'],'terminal')
    check(not any(z.get(k,0) for k in ['Cancelled','ValidationFailure','TailObserverFailure','SendQueueBackpressureRetries']),'error or retries')
    check(z['MeasurementDurationSeconds']>=20 and z['WarmupDurationSeconds']>=5,'short window')
    return z
def save(path,obj):
    with path.open('x') as f:
        json.dump(obj,f,indent=2)
def output(*args):
    return sp.check_output(args,text=True).strip()
def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()
def main(rt,tr,pool):
    plan=list(rows(rt,tr,pool))
    out=P('evidence').absolute()
    out.mkdir()
    save(out/'plan.json',plan)
    save(P('global.json'),{'sdk':{'version':'10.0.102','rollForward':'disable'}})
    check(output('dotnet','--version')=='10.0.102','SDK')
    affinity=sorted(os.sched_getaffinity(0))
    cpu=affinity[:min(4,len(affinity))]
    os.sched_setaffinity(0,cpu)
    os.environ.update(DOTNET_PROCESSOR_COUNT=str(len(cpu)),DOTNET_gcServer='0',DOTNET_CLI_TELEMETRY_OPTOUT='1')
    meta=dict(commit=os.environ['GITHUB_SHA'],run=os.environ['GITHUB_RUN_ID'],attempt=os.environ['GITHUB_RUN_ATTEMPT'],
              sdk=output('dotnet','--info'),cpu=output('lscpu'),affinity=cpu,host=output('uname','-a'),
              limits={k:P('/sys/fs/cgroup',k).read_text() for k in ['cpu.max','memory.max']},
              workflow=digest(P('diagnostic/.github/workflows/performance-evidence.yml')),driver=digest(P(__file__)),pins=pins)
    save(out/'host.json',meta)
    bins={}
    for arm,(sha,tree) in pins.items():
        check(output('git','-C',arm,'rev-parse','HEAD','HEAD^{tree}').splitlines()==[sha,tree],'identity')
        check(not output('git','-C',arm,'status','--porcelain'),'dirty')
        for project in ('SharpLink.LoadTest','SharpLink.StreamLoadTest'):
            target=P('payload',arm,project).absolute()
            with (out/f'{arm}-{project}.build').open('x') as f:
                sp.run(['dotnet','publish',f'{arm}/test/{project}/{project}.csproj','-c','Release','-f','net10.0','-r','linux-x64',
                        '--self-contained','true','-p:RuntimeFrameworkVersion=10.0.16','-p:PublishAot='+str(rt=='aot').lower(),
                        '--disable-build-servers','-o',target],stdout=f,stderr=sp.STDOUT,check=True)
            exe=target/project
            check(exe.is_file() and (target/(project+'.dll')).exists()==(rt=='jit'),'runtime payload')
            bins[arm,project]=exe
            save(out/f'{arm}-{project}.hashes.json',{f.name:digest(f) for f in target.iterdir() if f.is_file()})
        check(not output('git','-C',arm,'status','--porcelain'),'checkout changed')
    entries=[]
    for idx,x in enumerate(plan):
        arm=x['arm']
        stream=x['op']=='duplex'
        exe=bins[arm,'SharpLink.StreamLoadTest' if stream else 'SharpLink.LoadTest']
        raw=out/f'{idx:03}.json'
        args=[str(exe),'--mode','local','--transport',tr,'--operation',x['op'],'--stream-size' if stream else '--payload-size',
              str(x['payload']),'--concurrency',str(x['concurrency']),'--profile','balanced','--min-connections','1',
              '--max-connections',pool,'--max-send-queue-bytes','67108864','--warmup','5','--duration','20',
              '--maximum-recorded-operations','30000000','--json-output',str(raw)]
        if not stream:
            args+=['--metrics-port','0']
        t=time.monotonic()
        with raw.with_suffix('.log').open('xb') as f:
            p=sp.Popen(args,cwd=exe.parent,env=dict(os.environ,SHARPLINK_COMMIT=pins[arm][0]),stdout=f,stderr=sp.STDOUT)
            _,status,u=os.wait4(p.pid,0)
            p.returncode=os.waitstatus_to_exitcode(status)
        receipt=dict(x,argv=args,exit=p.returncode,wall=time.monotonic()-t,processCpuSeconds=u.ru_utime+u.ru_stime,
                     rssKiB=u.ru_maxrss,usable=False,rawHash=digest(raw) if raw.exists() else None)
        try:
            check(p.returncode==0,'process')
            z=valid(json.loads(raw.read_bytes()),x)
            receipt.update(usable=True,stageThroughDrainCpuUsPerOp=z['Evidence']['CpuMilliseconds']*1000/z['Success'],
                           metrics={k:z[k] for k in ['Qps','P50Us','P95Us','P99Us','P999Us','Success','Failure','MeasurementDurationSeconds','DrainDurationSeconds']})
        except (ValueError,KeyError,TypeError,OSError) as error:
            receipt.update(usable=False,reason=str(error))
        save(raw.with_suffix('.receipt.json'),receipt)
        entries.append(receipt)
    comparisons=[]
    for i in range(0,len(entries),2):
        a,b=sorted(entries[i:i+2],key=lambda x:x['arm'])
        pair=dict(index=i,shape=plan[i],bothUsable=a['usable'] and b['usable'])
        if pair['bothUsable']:
            for key in ['Qps','P50Us','P95Us','P99Us','P999Us','stageThroughDrainCpuUsPerOp']:
                left=a.get(key,a['metrics'].get(key))
                right=b.get(key,b['metrics'].get(key))
                pair[key]=[left,right,right/left if left and right is not None else None]
        comparisons.append(pair)
    save(out/'pairs.json',comparisons)
if __name__=='__main__':
    main(*sys.argv[1:])
