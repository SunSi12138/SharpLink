import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

here = Path(__file__).resolve().parent
repo = here.parents[1]
out = repo / 's03-followup-results'
out.mkdir(exist_ok=False)
src = '13edd8492ddae43e7840b6800679efa51d18e1f6'
tree = '2337ce9df5a497e88028523f2dd1fb6ab420fadc'
patch_commit = '1f61bd9c3081fe7c8f94a6c2341f9541e206924b'
expected_trees = {'dev': tree,
                  'shared': '4c46fcb05dc145c338798c7f8457038782b1a1e4',
                  'reused': 'bf759c782f72a45c67e589991eb07e370d96f1b3'}
files = ('src/SharpLink.Abstractions/GeneratedMoveDeadlineScope.cs',
         'src/SharpLink.Abstractions/SharpLinkTimer.GeneratedMove.cs',
         'src/SharpLink.Abstractions/SharpLinkTimer.cs',
         'src/SharpLink.Runtime/RpcSession.GeneratedServerBridge.cs')
dotnet = Path(shutil.which('dotnet')).resolve()
work = Path(tempfile.mkdtemp(prefix='s03followup', dir=os.environ.get('RUNNER_TEMP')))
env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_CLI_USE_MSBUILD_SERVER='0',
           MSBUILDDISABLENODEREUSE='1')
def run(argv, cwd=repo, filename=None):
    if filename:
        with (out / filename).open('wb') as log:
            subprocess.run(argv, cwd=cwd, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=600, check=True)
        return
    return subprocess.check_output(argv, cwd=cwd, env=env, text=True, timeout=100).strip()
def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()
assert run(['git','rev-parse',f'{src}^{{tree}}']) == tree
manifest = {'base':src,'tree':tree,'patchCommit':patch_commit,'workflowSha':os.getenv('GITHUB_SHA'),'os':os.getenv('ImageOS'),
            'image':os.getenv('ImageVersion'),'dotnet':run([dotnet,'--info']), 'arms':{},
            'harness':{p.name:sha(p) for p in here.iterdir() if p.is_file()}}
for arm in ('dev','shared','reused'):
    checkout, app = work/f'sdk11-{arm}-src', work/f'sdk11-{arm}-app'
    run(['git','-c','core.autocrlf=false','worktree','add','--detach',checkout,src])
    assert run([dotnet,'--version'],checkout) == '11.0.100'
    if arm != 'dev':
        # Read Git object bytes, not the CRLF-converted Windows checkout.
        patch = subprocess.check_output(
            ['git','show',f'{patch_commit}:eng/s03-followup/{arm}.patch'],
            cwd=repo, env=env, timeout=100)
        subprocess.run(['git','-c','core.autocrlf=false','apply','--index','--unidiff-zero','-'],
                       input=patch, cwd=checkout, env=env, timeout=100, check=True)
    assert set(run(['git','diff','--cached','--name-only'],checkout).splitlines()) == (set() if arm=='dev' else set(files))
    assert not run(['git','diff','--name-only'],checkout)
    actual_tree = run(['git','write-tree'],checkout)
    if actual_tree != expected_trees[arm]:
        raise RuntimeError(f'{arm}: expected {expected_trees[arm]}, got {actual_tree}')
    manifest['arms'][arm]={'tree':actual_tree,
                           'sources':{f:sha(checkout/f) for f in files if (checkout/f).is_file()}}
    (out/'build-provenance.json').write_text(json.dumps(manifest,indent=2)+'\n')
    app.mkdir()
    for name in ('Program.cs','S03.csproj'):
        shutil.copyfile(here/name,app/name)
    run([dotnet,'build',app/'S03.csproj','-c','Release','-m:1',f'-p:SharpLinkRoot={checkout}',
         '-p:UseSharedCompilation=false', '-v','minimal'],checkout,f'{arm}-build.log')
    assert not run(['git','diff','--name-only'],checkout)
env.update(S03_WORK=str(work),S03_DOTNET=str(dotnet),S03_OUTPUT=str(out))
raise SystemExit(subprocess.call([sys.executable,here/'run-triplet.py'],cwd=repo,env=env))
