from paired_data import select,pins
from paired_packages import *
from tempfile import TemporaryDirectory

def reject(fn,why):
    try:
        fn()
    except (ValueError,FileNotFoundError) as e:
        assert why in str(e),e
        return
    raise AssertionError('invalid evidence accepted')

for job in [('jit','tcp','1'),('aot','sharedmemory','4')]:
    plan=select(*job,'canary')
    assert len(plan)==4 and {(r['op'],r['arm']) for r in plan}=={(o,a) for o in ('empty','duplex') for a in 'AB'}
reject(lambda:select('aot','tcp','1','canary'),'allowlist')
reject(lambda:inspect_package(b'corrupt','A','SharpLink.Client',pins['A'][0]),'digest')
with TemporaryDirectory() as tmp:
    w=P(tmp)
    cache=w/'missing-cache'
    path=w/'assets.json'
    def attempt(key,item):
        path.write_text(json.dumps(dict(packageFolders={str(cache):{}},libraries={key:item})))
        check_assets(path,'A',cache,{})
    reject(lambda:attempt('SharpLink.Client/3.0.0',dict(type='package')),'mixed version')
    reject(lambda:attempt('SharpLink.Client/2.0.3',dict(type='package')),'missing-cache')
    reject(lambda:attempt('SharpLink.Client/2.0.3',dict(type='project',path='client.csproj')),'fallback')
    reject(lambda:attempt(BASE+'/2.0.3',dict(type='project',path='../../src/other.csproj')),'fallback')
    path.write_text('<Project><ItemGroup><ProjectReference Include="../../src/other.csproj"/></ItemGroup></Project>')
    reject(lambda:overlay(PROJECTS[0],path,'A',None),'unexpected link')
    path.write_text('<Project/>')
    reject(lambda:overlay(PROJECTS[0],path,'A',None),'fallback')
    folder=cache/'sharplink.client/2.0.3'
    folder.mkdir(parents=True)
    (folder/'sharplink.client.2.0.3.nupkg').write_bytes(b'wrong')
    reject(lambda:attempt('SharpLink.Client/2.0.3',dict(type='package')),'cached package')
    proof=w/'proof'
    probe={'SharpLink.Sdk':{'analyzers/dotnet/cs/SharpLink.Generator.dll':'abc'}}
    (w/'System.Text.Json.dll').write_bytes(b'fixture')
    proof.write_text('app\n11.0.1\nabc\nref\npath\n11.0.1\n'+sha(b'fixture')+'\nFalse\n')
    confirm_compiler(proof,'app',probe,w)
    proof.write_text(proof.read_text().replace('11.0.1','11.0.0'))
    reject(lambda:confirm_compiler(proof,'app',probe,w),'compiler host')
print('Package isolation, digest, compiler and both canary plan controls passed')
