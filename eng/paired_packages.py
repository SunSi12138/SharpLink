"""Offline package identity, project overlay and compiler evidence for the paired study."""
from pathlib import Path as P
import hashlib, io, json, os, shutil, subprocess as sp, xml.etree.ElementTree as ET, zipfile

PINS=json.loads(P(__file__).with_name('paired_packages.json').read_bytes())
GATE='dced073ff09db75a375d0faa3095bd5f53b6fb88eb36b30f83205d2d335af0bd'
VERS={'A':'2.0.3','B':'3.0.0'}
BASE='SharpLink.LoadTestBase'
PROJECTS=('SharpLink.LoadTest','SharpLink.StreamLoadTest')
LIBS={'SharpLink.'+n for n in ['Abstractions','Client','Runtime','Server','Sdk','Serializer.SharpPack']}
GEN='SharpLink.Generator'
def require(ok,msg):
    if not ok:
        raise ValueError(msg)
def sha(data):
    return hashlib.sha256(data).hexdigest()
def write(path,obj):
    with path.open('x') as f:
        json.dump(obj,f,indent=2,sort_keys=True)

def inspect_package(data,arm,name,commit):
    require(sha(data)==PINS[arm][name],'package digest '+name)
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        names=z.namelist()
        require(len(names)==len(set(names)) and ('.signature.p7s' in names)==(arm=='A'),'signature or duplicates')
        m=ET.fromstring(z.read(name+'.nuspec'))
        require(m.findtext('.//{*}id')==name and m.findtext('.//{*}version')==VERS[arm]
                and m.find('.//{*}repository').get('commit')==commit,'package identity')
        return {f:sha(z.read(f)) for f in names if f.endswith('.dll')}

def prepare(arm,commit,workspace,evidence,old=None):
    feed=workspace/'feed'
    feed.mkdir(parents=True)
    manifest={}
    if arm=='B':
        blob=P('sealed/candidate.zip').read_bytes()
        require(sha(blob)==GATE,'Gate ZIP digest')
        archive=zipfile.ZipFile(io.BytesIO(blob))
        require(sorted(f for f in archive.namelist() if f.endswith('.nupkg'))==
                sorted(n+'.3.0.0.nupkg' for n in PINS['B']),'Gate package set')
    for name in PINS[arm]:
        file=name+'.'+VERS[arm]+'.nupkg'
        dest=feed/file
        if arm=='B':
            data=archive.read(file)
        elif old:
            data=(old/file).read_bytes()
        else:
            url='https://api.nuget.org/v3-flatcontainer/'+name.lower()+'/2.0.3/'+file.lower()
            data=sp.check_output(['curl','-q','--fail','--silent','--show-error','--max-time','60',
                                  '--max-filesize','16777216',url])
        manifest[name]=inspect_package(data,arm,name,commit)
        dest.write_bytes(data)
    write(evidence/(arm+'-packages.json'),dict(commit=commit,packages=PINS[arm],dlls=manifest))
    return manifest

def overlay(project,root,arm,probe):
    tree=ET.parse(root)
    refs=set()
    for group in tree.findall('ItemGroup'):
        for ref in group.findall('ProjectReference'):
            path=ref.get('Include').replace('\\','/')
            if path=='../'+BASE+'/'+BASE+'.csproj':
                require(project in PROJECTS and BASE not in refs,'unexpected base')
                refs.add(BASE)
                continue
            name=P(path).stem
            require(name in LIBS|{GEN} and path==f'../../src/{name}/{name}.csproj' and name not in refs,'unexpected link')
            refs.add(name)
            group.remove(ref)
            if name!=GEN:
                ET.SubElement(group,'PackageReference',Include=name,VersionOverride='['+VERS[arm]+']')
    require(refs==(LIBS|{GEN,BASE} if project in PROJECTS else LIBS-{'SharpLink.Sdk'}),'source fallback')
    if project in PROJECTS and probe:
        ET.SubElement(ET.SubElement(tree.getroot(),'ItemGroup'),'Analyzer',Include=str(probe))
    tree.write(root,encoding='utf-8')

def stage(arm,workspace,evidence,probe):
    # Only test source and pinned build properties are present. No product source tree.
    root=workspace/'consumer'
    for folder in ['Directory.Build.props','Directory.Packages.props']+['test/'+p for p in (*PROJECTS,BASE)]:
        src=P(arm)/folder
        dst=root/folder
        dst.parent.mkdir(exist_ok=True,parents=True)
        if src.is_dir():
            require(all(not f.is_symlink() and f.name not in ('bin','obj') for f in src.rglob('*')),'dirty inputs')
            shutil.copytree(src,dst)
            path=dst/(src.name+'.csproj')
            overlay(src.name,path,arm,probe)
            shutil.copyfile(path,evidence/(arm+'-'+path.name))
        else:
            shutil.copyfile(src,dst)
    config=workspace/'NuGet.Config'
    config.write_text('''<configuration>
<packageSources><clear/><add key="sealed" value="feed"/><add key="official" value="https://api.nuget.org/v3/index.json"/></packageSources>
<packageSourceMapping><packageSource key="sealed"><package pattern="SharpLink.*"/></packageSource>
<packageSource key="official"><package pattern="*"/></packageSource></packageSourceMapping>
<auditSources><clear/><add key="official" value="https://api.nuget.org/v3/index.json"/></auditSources>
</configuration>''')
    return root

def check_assets(path,arm,cache,manifest):
    assets=json.loads(path.read_bytes())
    require([P(p).resolve() for p in assets['packageFolders']]==[cache.resolve()],'unexpected package folder')
    seen=set()
    for key,item in assets['libraries'].items():
        name,version=key.split('/',1)
        if item['type']=='project':
            require(name==BASE and item['path'].replace('\\','/')=='../'+BASE+'/'+BASE+'.csproj','project fallback')
            continue
        require(item['type']=='package','unexpected asset')
        if not name.lower().startswith('sharplink.'):
            continue
        require(name in LIBS and version==VERS[arm],'mixed version')
        folder=cache/name.lower()/version
        raw=folder/(name.lower()+'.'+version+'.nupkg')
        require(sha(raw.read_bytes())==PINS[arm][name],'cached package mismatch')
        for file,digest in manifest[name].items():
            require(sha((folder/file).read_bytes())==digest,'cached DLL mismatch')
        seen.add(name)
    require(seen==LIBS,'incomplete product set')
    return sorted(assets['libraries'])

def witness(out):
    sdk,= [P(line.split('[',1)[1].rstrip(']'))/'11.0.101' for line in
           sp.check_output(['dotnet','--list-sdks'],text=True).splitlines() if line.startswith('11.0.101 ')]
    compiler=sdk/'Roslyn/bincore'
    runtime=sdk.parent.parent/'shared/Microsoft.NETCore.App/11.0.1'
    require((runtime/'System.Text.Json.dll').is_file(),'missing serviced host')
    probe=P('PairedWitness.dll').absolute()
    refpack=sdk.parent.parent/'packs/Microsoft.NETCore.App.Ref/10.0.16/ref/net10.0'
    require((refpack/'System.Collections.Immutable.dll').is_file(),'net10 reference pack')
    refs=sorted(refpack.glob('*.dll'))+[compiler/'Microsoft.CodeAnalysis.dll']
    with (out/'probe.build').open('x') as log:
        sp.run(['dotnet','exec','--fx-version','11.0.1',compiler/'csc.dll','-noconfig','-nostdlib+',
                '-warnaserror+','-target:library','-out:'+str(probe),*['-r:'+str(f) for f in refs],
                P(__file__).with_name('PairedWitness.cs')],check=True,stdout=log,stderr=sp.STDOUT)
    write(out/'witness.json',dict(probe=sha(probe.read_bytes()),compiler=sha((compiler/'csc.dll').read_bytes()),
                                  immutableRef=sha((refpack/'System.Collections.Immutable.dll').read_bytes()),
                                  hostJson=sha((runtime/'System.Text.Json.dll').read_bytes())))
    return probe,runtime

def confirm_compiler(proof,project,manifest,runtime):
    app,host,generator,ref,path,version,digest,previous=proof.read_text().splitlines()
    require(app==project and host=='11.0.1','compiler host')
    sdk=manifest['SharpLink.Sdk']
    require(generator.lower()==sdk['analyzers/dotnet/cs/SharpLink.Generator.dll'],'generator drift')
    allowed={sha((runtime/'System.Text.Json.dll').read_bytes())}
    if 'analyzers/dotnet/cs/System.Text.Json.dll' in sdk:
        allowed.add(sdk['analyzers/dotnet/cs/System.Text.Json.dll'])
    require(version.split('+')[0]=='11.0.1' and digest.lower() in allowed,'compiler JSON drift')

def payload(project,folder,target,rt,manifest,prefix):
    if rt=='jit':
        inputs={f.name:sha(f.read_bytes()) for f in target.glob('SharpLink.*.dll')}
    else:
        rsp,=folder.glob('obj/Release/net10.0/linux-x64/native/*.ilc.rsp')
        shutil.copyfile(rsp,str(prefix)+'.ilc.rsp')
        sources={}
        inputs={}
        for i,line in enumerate(rsp.read_text().splitlines()):
            if i and not line.startswith('-r:'):
                continue
            path=(folder/line.removeprefix('-r:').strip('"')).resolve()
            sources[str(path)]=sha(path.read_bytes())
            if path.name.startswith('SharpLink.'):
                require(path.name not in inputs,'duplicate native input')
                inputs[path.name]=sources[str(path)]
        write(P(str(prefix)+'.native.json'),sources)
    require(set(inputs)-{project+'.dll',BASE+'.dll'}=={n+'.dll' for n in LIBS},'product set')
    for n in LIBS:
        require(inputs[n+'.dll']==manifest[n]['lib/net10.0/'+n+'.dll'],'payload changed '+n)

def build(arm,commit,out,rt,probe,runtime):
    w=P('study',arm).absolute()
    manifest=prepare(arm,commit,w,out)
    root=stage(arm,w,out,probe)
    cache=w/'packages'
    require(not cache.exists(),'nonempty cache')
    env=dict(os.environ,NUGET_PACKAGES=str(cache),NUGET_HTTP_CACHE_PATH=str(w/'http'),
             DOTNET_CLI_HOME=str(w/'cli'),DOTNET_NOLOGO='1',DOTNET_CLI_UI_LANGUAGE='en-US')
    if arm=='A':
        with (out/'signed.log').open('x') as f:
            sp.run(['dotnet','nuget','verify','--all',*sorted((w/'feed').glob('*.nupkg'))],
                   check=True,env=env,stdout=f,stderr=sp.STDOUT)
    bins={}
    for project in PROJECTS:
        folder=root/'test'/project
        csproj=folder/(project+'.csproj')
        target=w/'publish'/project
        prefix=out/(arm+'-'+project)
        proof=out/(prefix.name+'.compiler')
        env['PAIR_WITNESS']=str(proof)
        props=['-p:RuntimeFrameworkVersion=10.0.16','-p:PublishAot='+str(rt=='aot').lower(),
               '-p:NuGetAudit=true','-p:NuGetAuditMode=all','-p:NuGetAuditLevel=low',
               '-p:TreatWarningsAsErrors=true','-p:UseSharedCompilation=false','-p:Configuration=Release',
               '-p:SelfContained=true','-r','linux-x64','--disable-build-servers']
        with (out/(prefix.name+'.build')).open('x') as f:
            def invoke(args):
                sp.run(['dotnet',*args,*props],env=env,check=True,stdout=f,stderr=sp.STDOUT)
            invoke(['restore',csproj,'--configfile',w/'NuGet.Config','--no-http-cache'])
            assets=folder/'obj/project.assets.json'
            graph=check_assets(assets,arm,cache,manifest)
            shutil.copyfile(assets,out/(prefix.name+'.assets.json'))
            require('Microsoft.NETCore.App.Runtime.linux-x64/10.0.16' in graph or
                    (cache/'microsoft.netcore.app.runtime.linux-x64/10.0.16').is_dir(),'runtime pack')
            invoke(['publish',csproj,'--no-restore','-c','Release','-f','net10.0','-o',target])
        confirm_compiler(proof,project,manifest,runtime)
        payload(project,folder,target,rt,manifest,prefix)
        exe=target/project
        require(exe.is_file() and (target/(project+'.dll')).exists()==(rt=='jit'),'payload kind')
        bins[arm,project]=exe
        write(out/(prefix.name+'.hashes.json'),{f.name:sha(f.read_bytes()) for f in target.iterdir() if f.is_file()})
    return bins
