"""Run with python3 eng/test_paired_data.py on Linux. No network or workload."""
from paired_data import pins,select,valid,run_stage
from collections import Counter
from itertools import product
from pathlib import Path
import os,sys,tempfile,time

def rejects(f):
    try:
        f()
    except (ValueError,KeyError):
        return
    raise AssertionError('bad receipt accepted')

def sample(x):
    op=x['op']
    cfg=dict(Mode=0,Transport=0 if x['transport']=='tcp' else 4,PerformanceProfile=0,Operation=op,
             ConcurrencyConfig=[x['concurrency']],MinConnections=1,MaxConnections=int(x['pool']),
             MaxSendQueueBytes=67108864,RecordingMode=1,MaximumRecordedOperations=30000000,
             WarmupSeconds=5,DurationSeconds=20)
    cfg['StreamSize' if op=='duplex' else 'PayloadSize']=x['payload']
    z=dict(Operation=op,Concurrency=x['concurrency'],WorkerCount=x['concurrency'],MaximumSampleCapacity=30000000,
           RecorderMode='formal',RecorderVersion='worker-local-shared-capacity-v4',FormalComparable=True,Failure=0,
           Success=100,OperationsCompleted=100,OperationsStartedDuringMeasurement=100,SampleCount=100,
           ErrorRatePercent=0,MeasurementDurationSeconds=19.9993607,WarmupDurationSeconds=4.999,
           DrainDurationSeconds=.25,Evidence={'CpuMilliseconds':20},Qps=100/19.9993607,
           MinUs=0,P50Us=1,P95Us=2,P99Us=3,P999Us=4,MaxUs=5,AvgUs=2)
    if op=='duplex':
        z.update(Cancelled=0,ValidationFailure=0)
    else:
        z.update(TailObserverFailure=0,SendQueueBackpressureRetries=8 if op=='oneway' else 0)
    return dict(SchemaVersion=1,Workload='SharpLink.StreamLoadTest' if op=='duplex' else 'SharpLink.LoadTest',
                SourceCommit=pins[x['arm']][0],Runtime='.NET 10.0.16',OperatingSystem='Ubuntu 24.04 LTS',
                ProcessArchitecture='X64',OsArchitecture='X64',ServerGc=False,ProcessorCount=4,Configuration=cfg,Results=[z])

allrows=[]
for j in product(['jit','aot'],['tcp','sharedmemory'],['1','4']):
    rows=select(*j,'full')
    assert len(rows)==60
    for a,b in zip(rows[::2],rows[1::2]):
        assert a['arm']+b['arm']==a['order'] and a|{'arm':b['arm']}==b
    for x in rows:
        valid(sample(x),x,4)
    allrows.extend(rows)
assert Counter(x['order'] for x in allrows[::2])=={'AB':120,'BA':120}
canary=select('jit','tcp','1','canary')
assert len(canary)==4 and {(x['arm'],x['op']) for x in canary}==set(product('AB',['empty','duplex']))
rejects(lambda:select('jit','sharedmemory','1','canary'))
x=canary[0]
d=sample(x)
for key,bad in dict(Runtime='.NET 10.0.15',SchemaVersion=2,Workload='unknown',SourceCommit='wrong',
                    ProcessorCount=2,ProcessArchitecture='Arm64',OperatingSystem='Windows').items():
    rejects(lambda:valid(d|{key:bad},x,4))
for key,bad in dict(Mode=1,Transport=4,Operation='echo',RecordingMode=0,MaxSendQueueBytes=1,
                    ConcurrencyConfig=[32],MaximumRecordedOperations=1).items():
    rejects(lambda:valid(d|dict(Configuration=d['Configuration']|{key:bad}),x,4))
for key,bad in dict(Failure=1,MeasurementDurationSeconds=19.5,OperationsCompleted=99,SampleCount=0,
                    SendQueueBackpressureRetries=1,Qps=0,P99Us=float('nan'),P999Us=1,
                    Evidence={'CpuMilliseconds':float('inf')},RecorderVersion='bad',FormalComparable=False).items():
    rejects(lambda:valid(d|dict(Results=[d['Results'][0]|{key:bad}]),x,4))
from paired_data import memory, enough, oom_guard, SPARE
assert select('jit','tcp','4','canary60')==select('jit','tcp','4','follow60')[:2]
for rt,pool,order in [('jit','1','BA'),('jit','4','AB'),('aot','1','AB'),('aot','4','BA')]:
    case=select(rt,'tcp',pool,'follow60')
    assert case==[r for r in select(rt,'tcp',pool,'full') if r['op']=='oneway']
    assert [r['order'] for r in case[::2]]==[order,order[::-1],order]
    for r in case:
        assert (r['concurrency'],r['payload'])==(1,0)
        d=sample(r)
        rejects(lambda:valid(d,r,4,60000000))
        d['Configuration']['MaximumRecordedOperations']=60000000
        rejects(lambda:valid(d,r,4,60000000))
        d['Results'][0]['MaximumSampleCapacity']=60000000
        valid(d,r,4,60000000)
        rejects(lambda:valid(d,r,4))
        for n in (60000000,60000001):
            z=d['Results'][0]
            z.update(Success=n,OperationsCompleted=n,OperationsStartedDuringMeasurement=n,
                     SampleCount=n,Qps=n/z['MeasurementDurationSeconds'])
            if n==60000000:
                valid(d,r,4,60000000)
            else:
                rejects(lambda:valid(d,r,4,60000000))
rejects(lambda:select('jit','tcp','1','canary60'))
rejects(lambda:select('aot','tcp','4','canary60'))
rejects(lambda:select('jit','sharedmemory','4','follow60'))
base='/sys/fs/cgroup/job'
limits=dict(mode='v2',values={base+'/memory.max':str(SPARE+10)},unavailable={})
data={'/proc/meminfo':'MemAvailable:    4000000 kB',base+'/memory.events':'oom 1\noom_kill 0',
      base+'/memory.current':'10'}
data['/proc/meminfo']='MemAvailable: 3145727 kB'
rejects(lambda:enough(memory(limits,data.__getitem__)))
data['/proc/meminfo']='MemAvailable: 4000000 kB'
m=memory(limits,data.__getitem__)
enough(m)
assert m['rootLimit']=='unknown'
data[base+'/memory.current']='11'
rejects(lambda:enough(memory(limits,data.__getitem__)))
data[base+'/memory.events']='oom 2\noom_kill 1'
rejects(lambda:oom_guard(m,memory(limits,data.__getitem__)))
rejects(lambda:memory(limits|dict(values={}),data.__getitem__))
rejects(lambda:memory(limits|dict(unavailable={'hidden':'PermissionError'}),data.__getitem__))
rejects(lambda:memory(limits|dict(mode='v1'),data.__getitem__))
print('OneWay 60M plan, paired order, symmetric caps, spare memory and OOM controls passed')
with tempfile.TemporaryDirectory() as tmp:
    log=Path(tmp)/'partial.log'
    child='import subprocess,sys,time; p=subprocess.Popen([sys.executable,"-c","import time; time.sleep(30)"]); print(p.pid,file=sys.stderr,flush=True); time.sleep(30)'
    r=run_stage([sys.executable,'-c',child],os.environ.copy(),log,timeout=1)
    assert r['timeout'] and r['exit']<0
    pid=int(log.read_text().strip())
    stat=Path(f'/proc/{pid}/stat')
    for _ in range(100):
        if not stat.exists():
            break
        time.sleep(.01)
    assert not stat.exists()
    r=run_stage([sys.executable,'-c','print(42)'],os.environ.copy(),Path(tmp)/'ok.log',timeout=2)
    assert r['exit']==0 and not r['timeout']
    r=run_stage([sys.executable,'-c','import time;time.sleep(4)'],os.environ.copy(),
                Path(tmp)/'rss.log',timeout=3,rss_limit_kib=1)
    assert r['rssStop'] and not r['timeout'] and r['exit']<0
print('480 synthetic receipts, 120 AB + 120 BA, 4 canary arms, rejection and process group controls passed')
