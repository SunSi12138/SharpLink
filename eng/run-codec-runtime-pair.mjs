// Run on the actual desktop target, not a cross-compiler. The probe owns the corpus and verdicts.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';

const host = process.argv[2];
const rid = host?.replace(/^windows-/, 'win-').replace(/^macos-/, 'osx-');
if (!/^(win|linux|osx)-(x64|arm64)$/.test(rid)) throw new Error('Expected desktop matrix id');
const sha = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
const sdk = execFileSync('dotnet', ['--version'], { encoding: 'utf8' }).trim();
if (sha !== process.env.SHARPLINK_COMMIT || sdk !== process.env.SHARPLINK_SDK_VERSION)
    throw new Error('The checkout and selected SDK must match the workflow identity');

const root = 'artifacts/codec-runtime-pair';
const project = 'test/SharpLink.CodecCompatibility/SharpLink.CodecCompatibility.csproj';
const lanes = ['jit10', 'jit11', 'aot10', 'aot11'];
const probe = lane => `${root}/bin/${lane}/SharpLink.CodecCompatibility${process.platform === 'win32' ? '.exe' : ''}`;
const run = (exe, ...args) => execFileSync(exe, args, { stdio: 'inherit' });
if (existsSync(root)) throw new Error(`Use a fresh checkout; output already exists: ${root}`);
mkdirSync(root, { recursive: true });

try {
    for (const lane of lanes) {
        const native = lane.startsWith('aot');
        const major = lane.slice(-2);
        run('dotnet', 'publish', project, '-c', 'Release', '-r', rid, '-o', `${root}/bin/${lane}`,
            `-p:SharpLinkCodecNet11=${major === '11'}`, `-p:PublishAot=${native}`, `-p:SelfContained=${native}`);
        const corpus = `${root}/corpora/${lane}`;
        run(probe(lane), 'produce', '--output', corpus);
        const manifest = JSON.parse(readFileSync(`${corpus}/manifest.json`, 'utf8'));
        const expected = `${host}-hosted-desktop-${native ? 'nativeaot' : 'coreclr'}-net${major}`;
        if (manifest.platformTag !== expected || manifest.runtimeIdentifier !== rid ||
            manifest.sharpLinkCommit !== sha || manifest.sdkVersion !== sdk)
            throw new Error(`Mismatched producer on ${host}: ${lane}`);
    }
    for (const lane of lanes)
        run(probe(lane), 'verify', '--input', `${root}/corpora`, '--output', `${root}/reports/${lane}/verification.json`);
    run(probe('jit10'), 'summarize', '--input', `${root}/reports`, '--output', `${root}/summary`, '--profile', 'runtime-pair');
} finally {
    const hashes = readdirSync(root, { recursive: true, withFileTypes: true })
        .filter(entry => entry.isFile())
        .map(entry => {
            const path = `${entry.parentPath}/${entry.name}`.replaceAll('\\', '/');
            const hash = createHash('sha256').update(readFileSync(path)).digest('hex');
            return `${hash}  ${path.slice(root.length + 1)}`;
        });
    writeFileSync(`${root}/SHA256SUMS`, hashes.sort().join('\n') + '\n');
}
