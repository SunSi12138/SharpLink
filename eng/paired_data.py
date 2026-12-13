"""Diagnostic data only. No cross-job ratios or performance thresholds."""
import math, signal, platform, hashlib, json, os, subprocess as sp, sys, time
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
def finite(v,field):
    check(type(v) in (int,float) and math.isfinite(v) and v>=0,field)
    return v
def exact(v,e,field):
    check(type(v)==type(e) and v==e,field)
def valid(d,x,processors):
    stream=x['op']=='duplex'
    exact(d['SchemaVersion'],1,'schema')
    exact(d['Workload'],'SharpLink.StreamLoadTest' if stream else 'SharpLink.LoadTest','workload')
    check(d['SourceCommit']==pins[x['arm']][0] and d['Runtime']=='.NET 10.0.16','source/runtime')
    check('ubuntu' in d['OperatingSystem'].lower() or 'linux' in d['OperatingSystem'].lower(),'Linux report')
    check(d['OsArchitecture']==d['ProcessArchitecture']=='X64' and d['ServerGc'] is False,'arch/GC')
    exact(d['ProcessorCount'],processors,'processors')
    check(isinstance(d['Results'],list) and len(d['Results'])==1,'single stage')
    z=d['Results'][0]
    cfg=d['Configuration']
    config=dict(Mode=0,Transport={'tcp':0,'sharedmemory':4}[x['transport']],PerformanceProfile=0,
                Operation=x['op'],ConcurrencyConfig=[x['concurrency']],MinConnections=1,MaxConnections=int(x['pool']),
                MaxSendQueueBytes=67108864,RecordingMode=1,MaximumRecordedOperations=30000000,
                WarmupSeconds=5,DurationSeconds=20)
    config['StreamSize' if stream else 'PayloadSize']=x['payload']
    for key,value in config.items():
        exact(cfg[key],value,key)
    exact(cfg['ConcurrencyConfig'][0],x['concurrency'],'config concurrency')
    for key,value in dict(Operation=x['op'],Concurrency=x['concurrency'],WorkerCount=x['concurrency'],
                          MaximumSampleCapacity=30000000,RecorderMode='formal',RecorderVersion='worker-local-shared-capacity-v4',
                          FormalComparable=True,Failure=0).items():
        exact(z[key],value,key)
    n=z['Success']
    check(type(n)==int and 0<n<=30000000,'sample capacity')
    for key in ('OperationsCompleted','OperationsStartedDuringMeasurement','SampleCount'):
        exact(z[key],n,key)
    for key in ('Cancelled','ValidationFailure','TailObserverFailure'):
        if key in z or (key=='TailObserverFailure')!=stream:
            exact(z[key],0,key)
    retries=z.get('SendQueueBackpressureRetries',0) if stream else z['SendQueueBackpressureRetries']
    check(type(retries)==int and retries>=0 and (x['op']=='oneway' or retries==0),'retries')
    check(finite(z['ErrorRatePercent'],'errors')==0,'errors')
    elapsed=finite(z['MeasurementDurationSeconds'],'elapsed')
    warm=finite(z['WarmupDurationSeconds'],'warmup')
    # Data completeness only. Allow at most 50 ms timer undershoot, never pad the denominator.
    check(elapsed>=19.95 and warm>=4.95,'materially short stage')
    finite(z['DrainDurationSeconds'],'drain')
    finite(z['Evidence']['CpuMilliseconds'],'stage CPU')
    check(math.isclose(finite(z['Qps'],'QPS'),n/elapsed,rel_tol=1e-8),'QPS inconsistent')
    times=[finite(z[k],k) for k in ['MinUs','P50Us','P95Us','P99Us','P999Us','MaxUs']]
    check(times==sorted(times) and times[0]<=finite(z['AvgUs'],'average')<=times[-1],'latency order')
    return z

def run_stage(args,env,log,timeout=100):
    # Dedicated Linux process group. Keep combined output even on timeout or cancellation.
    start=time.monotonic()
    with log.open('xb') as f:
        p=sp.Popen(args,cwd=P(args[0]).parent,env=env,stdout=f,stderr=sp.STDOUT,start_new_session=True)
        timed_out=False
        try:
            while True:
                pid,status,u=os.wait4(p.pid,os.WNOHANG)
                if pid:
                    break
                remaining=timeout-(time.monotonic()-start)
                if remaining<=0:
                    timed_out=True
                    os.killpg(p.pid,signal.SIGKILL)
                    _,status,u=os.wait4(p.pid,0)
                    break
                time.sleep(min(.05,remaining))
            p.returncode=os.waitstatus_to_exitcode(status)
        finally:
            try:
                os.killpg(p.pid,signal.SIGKILL)
            except ProcessLookupError:
                pass
            if p.returncode is None:
                p.wait()
        return dict(exit=p.returncode,timeout=timed_out,wall=time.monotonic()-start,
                    processCpuSeconds=u.ru_utime+u.ru_stime,rssKiB=u.ru_maxrss)

def save(path,obj):
    with path.open('x') as f:
        json.dump(obj,f,indent=2)
def output(*args):
    return sp.check_output(args,text=True).strip()
def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()
def select(rt,tr,pool,scope):
    plan=list(rows(rt,tr,pool))
    if scope=='canary':
        check((rt,tr,pool)==('jit','tcp','1'),'canary allowlist')
        return [x for x in plan if x['round']==1 and (x['op']=='duplex' or (x['op']=='empty' and x['concurrency']==1))]
    check(scope=='full','scope')
    return plan

def cgroup_limits(read=None):
    """Visible mounts only. Missing files and hidden ancestors imply unknown limits."""
    import re
    from pathlib import PurePosixPath as Path
    v1={'cpu':['cpu.cfs_quota_us','cpu.cfs_period_us'],
        'cpuset':['cpuset.cpus','cpuset.effective_cpus'],'memory':['memory.limit_in_bytes']}
    v2=['cpu.max','cpuset.cpus','cpuset.cpus.effective','memory.max']
    values,errors,groups,kinds={},{},[],set()
    def get(path,limit=4096):
        try:
            if read is None:
                f=P(path)
                if not path.startswith('/proc/self/') and f.resolve(strict=True)!=f:
                    raise ValueError('aliased path')
                with f.open(encoding='utf8') as stream:
                    text=stream.read(limit+1)
            else:
                text=read(path)
            if len(text)>limit:
                raise ValueError('oversize')
            return text.rstrip('\n')
        except (OSError,ValueError,RuntimeError) as exc:
            errors[path]=type(exc).__name__
            return None
    def rooted(s):
        if not s.startswith('/') or s.startswith('//') or '..' in s.split('/') or '\0' in s:
            raise ValueError('path')
        return Path(s)
    def mountpath(s):
        return rooted(re.sub(r'\\(040|011|012|134)',lambda m:chr(int(m[1],8)),s))
    for i,line in enumerate((get('/proc/self/cgroup',65536) or '').splitlines()):
        if i>=64:
            errors['groups']='truncated'
            break
        try:
            num,names,path=line.split(':',2)
            if not num.isdecimal() or (num=='0')!=(''==names):
                raise ValueError('membership')
            kind='v2' if num=='0' else 'v1'
            group=rooted(path)
            kinds.add(kind)
            controllers=set(names.split(',')) & v1.keys()
            if kind=='v2' or controllers:
                groups.append((kind,controllers,group))
        except ValueError:
            errors[f'group-{i}']='malformed'
    matched=set()
    for i,line in enumerate((get('/proc/self/mountinfo',1048576) or '').splitlines()):
        if i>=4096 or len(values)+len(errors)>=512:
            errors['mounts']='truncated'
            break
        try:
            fields,fs=line.split(' - ',1)
            fmt,_,opts=fs.split()[:3]
            if fmt not in ('cgroup','cgroup2'):
                continue
            root,point=map(mountpath,fields.split()[3:5])
            if point==Path('/') or point.parts[1] in ('proc','dev'):
                raise ValueError('mount')
        except ValueError:
            errors[f'mount-{i}']='malformed'
            continue
        for j,(kind,controllers,group) in enumerate(groups):
            if (kind=='v2')!=(fmt=='cgroup2') or not group.is_relative_to(root):
                continue
            files=v2 if kind=='v2' else [f for c in sorted(controllers) if c in opts.split(',') for f in v1[c]]
            if not files:
                continue
            matched.add(j)
            here=point/group.relative_to(root)
            if root!=Path('/'):
                errors[str(point)]='ancestors above mount hidden'
            for _ in range(64):
                if 'budget' in errors:
                    break
                for name in files:
                    key=str(here/name)
                    if len(values)+len(errors)>=512:
                        errors['budget']='truncated'
                        break
                    value=get(key)
                    if value is not None:
                        values[key]=value
                if here==point:
                    break
                here=here.parent
            else:
                errors[str(point)]='depth truncated'
    for j,(kind,controllers,_) in enumerate(groups):
        if j not in matched:
            errors[f'unmapped-{j}']=[kind,sorted(controllers)]
    mode='hybrid' if len(kinds)>1 else next(iter(kinds),'unknown')
    return dict(mode=mode,values=values,unavailable=errors or ({} if values else {'limits':'unknown'}))

def resources():
    return dict(affinity=sorted(os.sched_getaffinity(0)),visible=os.cpu_count(),
                processors=os.environ['DOTNET_PROCESSOR_COUNT'],limits=cgroup_limits())

def same_resources(a,b,cpu):
    samples=[r.get(k) for r in (a,b) for k in ('before','after')]
    return all(s and s==samples[0] and s['affinity']==cpu and s['processors']==str(len(cpu)) for s in samples)

def facilities():
    import shutil
    try:
        shm=shutil.disk_usage('/dev/shm')._asdict()
    except OSError as exc:
        shm={'unavailable':type(exc).__name__}
    return dict(shm=shm,tools={k:shutil.which(k) for k in ('clang','gcc','ld','objcopy')})

def main(rt,tr,pool,scope):
    started=time.monotonic()
    plan=select(rt,tr,pool,scope)
    check(sys.platform=='linux' and platform.machine()=='x86_64','host')
    def stop(signum,frame):
        raise SystemExit(128+signum)
    signal.signal(signal.SIGTERM,stop)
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
              limits=cgroup_limits(),visibleCpus=os.cpu_count(),initialAffinity=affinity,
              actualAffinity=sorted(os.sched_getaffinity(0)),facilities=facilities(),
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
    buildElapsed=time.monotonic()-started
    entries=[]
    for idx,x in enumerate(plan):
        arm=x['arm']
        stream=x['op']=='duplex'
        exe=bins[arm,'SharpLink.StreamLoadTest' if stream else 'SharpLink.LoadTest']
        raw=out/f'{idx:03}.json'
        args=[str(exe),'--mode','local','--transport',tr,'--operation',x['op'],'--stream-size' if stream else '--payload-size',
              str(x['payload']),'--concurrency',str(x['concurrency']),'--profile','balanced','--min-connections','1',
              '--max-connections',pool,'--max-send-queue-bytes','67108864','--recording','formal','--warmup','5','--duration','20',
              '--maximum-recorded-operations','30000000','--json-output',str(raw)]
        if not stream:
            args+=['--metrics-port','0']
        receipt=dict(x,argv=args,usable=False,before=resources())
        try:
            try:
                receipt.update(run_stage(args,dict(os.environ,SHARPLINK_COMMIT=pins[arm][0]),raw.with_suffix('.log')))
            finally:
                receipt['after']=resources()
            receipt.update(rawHash=digest(raw) if raw.exists() else None)
            check(not receipt['timeout'],'wall timeout')
            check(receipt['exit']==0,'process')
            data=json.loads(raw.read_bytes())
            z,=data['Results']
            receipt.update(actualSeconds=z['MeasurementDurationSeconds'],actualWarmup=z['WarmupDurationSeconds'],
                           retryCount=z.get('SendQueueBackpressureRetries',0),failures=z['Failure'])
            z=valid(data,x,len(cpu))
            receipt.update(timerUnderrun=z['MeasurementDurationSeconds']<20 or z['WarmupDurationSeconds']<5,
                           p999Sufficient=z['SampleCount']>=100000,
                           boundary='local accept including retries' if x['op']=='oneway' else 'end-to-end',
                           comparison='End-to-end only. Connection selection and duplex implementations may differ.')
            receipt.update(usable=True,stageThroughDrainCpuUsPerOp=z['Evidence']['CpuMilliseconds']*1000/z['Success'],
                           metrics={k:z[k] for k in ['Qps','P50Us','P95Us','P99Us','P999Us','Success','Failure','MeasurementDurationSeconds','DrainDurationSeconds']})
        except (ValueError,KeyError,TypeError,OSError,AttributeError,IndexError,OverflowError) as error:
            receipt.update(usable=False,reason=str(error))
        save(raw.with_suffix('.receipt.json'),receipt)
        entries.append(receipt)
    comparisons=[]
    for i in range(0,len(entries),2):
        a,b=sorted(entries[i:i+2],key=lambda x:x['arm'])
        stable=same_resources(a,b,cpu)
        pair=dict(index=i,shape=plan[i],sameResources=stable,
                  limitedProvenance=any(s[k]['limits']['unavailable'] for s in (a,b) for k in ('before','after')),
                  bothUsable=stable and a['usable'] and b['usable'])
        if not stable:
            pair['reason']='resource change or affinity mismatch'
        if pair['bothUsable']:
            for key in ['Qps','P50Us','P95Us','P99Us','P999Us','stageThroughDrainCpuUsPerOp']:
                left=a.get(key,a['metrics'].get(key))
                right=b.get(key,b['metrics'].get(key))
                pair[key]=[left,right,right/left if left and right is not None else None]
        comparisons.append(pair)
    save(out/'pairs.json',comparisons)
    elapsed=time.monotonic()-started
    save(out/'coverage.json',dict(usable=sum(p['bothUsable'] for p in comparisons),total=len(comparisons),
         limited=sum(p['limitedProvenance'] for p in comparisons),buildSeconds=buildElapsed,
         controllerSeconds=elapsed,jobBudgetSeconds=1500 if scope=='canary' else 3300,
         note='Controller duration excludes checkout, setup and upload. Remaining job time is unknown.'))
    if scope=='canary':
        check(len(comparisons)==2 and all(v['bothUsable'] for v in comparisons),'canary missing usable pair')
if __name__=='__main__':
    main(*sys.argv[1:])
