"""Offline cgroup fixtures. Run python eng/test_paired_cgroup.py."""
from paired_data import cgroup_limits

def fixture(groups,mounts,files):
    def read(path):
        if path=='/proc/self/cgroup':
            return groups
        if path=='/proc/self/mountinfo':
            return mounts
        if path not in files:
            raise FileNotFoundError(path)
        if files[path] is None:
            raise PermissionError(path)
        return files[path]
    return cgroup_limits(read)

v2=r'30 29 0:20 /tenant /custom\040cg rw - cgroup2 none rw'
v1='31 29 0:21 / /cpu rw - cgroup none rw,cpu,cpuacct'
mem='32 29 0:22 / /mem rw - cgroup none rw,memory'
sets='33 29 0:23 / /sets rw - cgroup none rw,cpuset'
data={'/custom cg/a/b/cpu.max':'200000 100000\n','/custom cg/a/memory.max':'4096',
      '/custom cg/cpuset.cpus.effective':'0-3','/custom cg/a/cpu.max':None}
d=fixture('0::/tenant/a/b',v2,data)
assert d['mode']=='v2' and d['values']=={k:v.strip() for k,v in data.items() if v}
assert d['unavailable']['/custom cg/a/cpu.max']=='PermissionError'
assert d['unavailable']['/custom cg/memory.max']=='FileNotFoundError'
assert d['unavailable']['/custom cg']=='ancestors above mount hidden'
groups='3:cpu,cpuacct:/job\n2:memory:/job\n1:cpuset:/job'
mounts='\n'.join([v1,mem,sets])
files={'/cpu/job/cpu.cfs_quota_us':'100000','/cpu/cpu.cfs_period_us':'50000',
       '/mem/job/memory.limit_in_bytes':'1024','/sets/job/cpuset.cpus':'2-3'}
d=fixture(groups,mounts,files)
assert d['mode']=='v1' and d['values']==files
d=fixture(groups+'\n0::/tenant/a/b',mounts+'\n'+v2,files|data)
assert d['mode']=='hybrid' and len(d['values'])==7
d=fixture('0::/',v2.replace('/tenant','/'),{})
assert not d['values'] and d['unavailable']['/custom cg/cpu.max']=='FileNotFoundError'
d=fixture('0::/tenant/../bad\nmalformed',v2,{})
assert d['mode']=='unknown' and len(d['unavailable'])==2
d=fixture('0::/tenant2/a','invalid\n'+v2+'\n'+v2.replace('/custom','/../custom'),{})
assert not d['values'] and set(d['unavailable'])=={'mount-0','mount-2','unmapped-0'}
d=cgroup_limits(lambda path: (_ for _ in ()).throw(PermissionError()))
assert d['mode']=='unknown' and list(d['unavailable'].values())==['PermissionError']*2
from paired_data import same_resources
s=dict(affinity=[0,1],processors='2',visible=8,limits=d)
a=dict(before=s,after=s)
assert same_resources(a,a,[0,1])
for change in [dict(affinity=[1]),dict(processors='1'),dict(visible=4),
               dict(limits=d|dict(values={'/cg/cpu.max':'200000 100000'})),
               dict(limits=d|dict(values={'/cg/cpuset.cpus':'1'}))]:
    b=dict(before=s|change,after=s|change)
    assert not same_resources(a,b,[0,1])
    assert not same_resources(a,a|dict(after=s|change),[0,1])
assert not same_resources(a,a,[2,3])
print('cgroup and resource drift fixtures passed')
