#!/usr/bin/env python3
"""Record final read-only gates and exact-source scope parity for A2/R1."""

from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
import time


ROOT = Path('/workspace/scratch/66eeece22d3d/SharpLink')
OUT = ROOT / 'artifacts/generated-move-deadline-study/gates-final'
BASELINE = 'cf52cefa70b80a3468e91c86bbd32cd12a1afc09'
REFS = {
    'baseline': BASELINE,
    'A2': '9b4a86579b257d40ef6f32d342d112e644250eb2',
    'R1': '07a981fc312c8c9ab4ee0243e12f5f4a8eb387a6',
}


def now() -> str:
    return datetime.now(timezone.utc).isoformat()


def write_json(path: Path, value: object) -> None:
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def run(name: str, command: list[str], timeout: int = 60) -> dict:
    directory = OUT / name
    directory.mkdir(parents=True, exist_ok=True)
    record = {'name': name, 'command': command, 'cwd': str(ROOT),
              'startedUtc': now(), 'timeoutSeconds': timeout}
    write_json(directory / 'command.json', record)
    started = time.monotonic()
    process = subprocess.Popen(command, cwd=ROOT, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, start_new_session=True)
    timed_out = False
    try:
        stdout, stderr = process.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        timed_out = True
        os.killpg(process.pid, signal.SIGKILL)
        stdout, stderr = process.communicate()
    (directory / 'stdout.txt').write_bytes(stdout)
    (directory / 'stderr.txt').write_bytes(stderr)
    record.update({'finishedUtc': now(), 'elapsedSeconds': round(time.monotonic() - started, 6),
                   'exitCode': process.returncode, 'timedOut': timed_out,
                   'stdoutBytes': len(stdout), 'stderrBytes': len(stderr)})
    write_json(directory / 'result.json', record)
    print(json.dumps({'name': name, 'exitCode': process.returncode, 'timedOut': timed_out,
                      'elapsedSeconds': record['elapsedSeconds']}, ensure_ascii=False), flush=True)
    return record


def git_bytes(*args: str) -> bytes:
    return subprocess.run(['git', *args], cwd=ROOT, check=True,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE).stdout


def source_parity() -> dict:
    bridge_path = 'src/SharpLink.Runtime/RpcSession.GeneratedServerBridge.cs'
    tail_path = 'src/SharpLink.Runtime/GeneratedOutputPhysicalTail.cs'
    start_marker = b'                    var send = SendGeneratedStreamChunkAsync('
    end_marker = b'                ThrowIfGeneratedStreamDeadlineExpired(deadline, deadlineTimeProvider, ref deadlineWon);'
    entries = {}
    slices = {}
    tails = {}
    for label, ref in REFS.items():
        commit = git_bytes('rev-parse', ref).decode().strip()
        tree = git_bytes('rev-parse', ref + '^{tree}').decode().strip()
        bridge = git_bytes('show', ref + ':' + bridge_path)
        tail = git_bytes('show', ref + ':' + tail_path)
        if bridge.count(start_marker) != 1:
            raise RuntimeError(f'{label}: expected exactly one send start marker')
        start = bridge.index(start_marker)
        end = bridge.index(end_marker, start)
        section = bridge[start:end]
        slices[label] = section
        tails[label] = tail
        (OUT / f'{label}-send-block.txt').write_bytes(section)
        (OUT / f'{label}-GeneratedOutputPhysicalTail.cs').write_bytes(tail)
        entries[label] = {
            'requestedRef': ref, 'commit': commit, 'tree': tree,
            'bridgeBlob': git_bytes('rev-parse', ref + ':' + bridge_path).decode().strip(),
            'bridgeWholeFileSha256': hashlib.sha256(bridge).hexdigest(),
            'sendBlockBytes': len(section),
            'sendBlockSha256': hashlib.sha256(section).hexdigest(),
            'tailBlob': git_bytes('rev-parse', ref + ':' + tail_path).decode().strip(),
            'tailBytes': len(tail), 'tailSha256': hashlib.sha256(tail).hexdigest(),
            'sendBlockEqualsBaseline': section == slices['baseline'],
            'tailWholeFileEqualsBaseline': tail == tails['baseline'],
        }
    result = {
        'createdUtc': now(), 'method': 'git show raw bytes; no newline or whitespace normalization',
        'sendBlockStartInclusive': start_marker.decode(),
        'sendBlockEndExclusive': end_marker.decode(),
        'files': {'bridge': bridge_path, 'physicalTail': tail_path},
        'refs': entries,
        'allSendBlocksByteIdentical': all(v == slices['baseline'] for v in slices.values()),
        'allPhysicalTailFilesByteIdentical': all(v == tails['baseline'] for v in tails.values()),
    }
    write_json(OUT / 'source-parity.json', result)
    print(json.dumps({'sourceParity': {
        'sendBlock': result['allSendBlocksByteIdentical'],
        'physicalTailWholeFile': result['allPhysicalTailFilesByteIdentical']} }), flush=True)
    return result


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    if (OUT / 'summary.json').exists():
        raise RuntimeError('Refusing to overwrite a completed run or repeat the stock build')
    commands = [
        ('regression-count-selftests', ['python3', '-m', 'unittest', 'eng/tests/test_regression_full_suite_counts.py']),
        ('maintainability-selftests', ['python3', 'eng/test-verify-maintainability.py']),
        ('project-reference-boundaries', ['python3', 'eng/check-project-reference-boundaries.py', '--dotnet',
                                          '/workspace/scratch/66eeece22d3d/toolchain/msbuild-host']),
        ('diff-check', ['git', 'diff', '--check', BASELINE]),
    ]
    with ThreadPoolExecutor(max_workers=4) as executor:
        runs = list(executor.map(lambda job: run(*job), commands))
    parity = source_parity()
    runs.append(run('stock-release-build', [
        '/workspace/scratch/66eeece22d3d/toolchain/run-dotnet', 'build',
        'Sharplink.slnx', '-c', 'Release', '-m:1', '/nodeReuse:false'], timeout=60))
    summary = {'createdUtc': now(), 'repositoryHeadAtFinish': git_bytes('rev-parse', 'HEAD').decode().strip(),
               'runs': runs, 'sourceParity': parity,
               'qualification': 'Self-tests and source parity do not constitute complete native, RPC, TCP, or performance gates.'}
    write_json(OUT / 'summary.json', summary)


if __name__ == '__main__':
    main()
