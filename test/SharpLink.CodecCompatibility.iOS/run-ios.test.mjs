import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const runner = fileURLToPath(new URL('./run-ios.mjs', import.meta.url));
const produce = ['produce', 'corpus', 'revision', '11', 'net11.0-ios/iossimulator-arm64'];

// Exercise the real CLI, including spawnSync's signal/timeout handling, without Xcode.
function fixture(t) {
    const cwd = mkdtempSync(path.join(tmpdir(), 'sharplink-ios-'));
    t.after(() => rmSync(cwd, { recursive: true, force: true }));
    writeFileSync(path.join(cwd, 'xcrun'), `#!/bin/sh
set -eu
echo "$*" >> commands
case "$2" in
    list) echo '{"devices":{"iOS-27":[{"isAvailable":true,"name":"iPhone","udid":"selected","state":"Booted"}]}}' ;;
    bootstatus) if [ -n "$FAIL_BOOT" ]; then echo "boot error" >&2; exit 9; fi ;;
    install) ;;
    get_app_container) echo "$PWD" ;;
    launch)
        if [ -n "$HANG" ]; then exec sleep 10; fi
        if [ -n "$RESULT" ]; then echo "$RESULT" > Documents/sharplink-result.json; fi
        echo "launched $SIMCTL_CHILD_SHARPLINK_MODE"
        ;;
    terminate) exit 3 ;;
    spawn) echo "simulator log" ;;
    *) exit 8 ;;
esac
`, { mode: 0o755 });

    const read = file => readFileSync(path.join(cwd, file), 'utf8');
    const run = (args, env = {}) => {
        const result = spawnSync(process.execPath, [runner, ...args], {
            cwd, timeout: 5_000, encoding: 'utf8', killSignal: 'SIGKILL',
            env: {
                ...process.env, PATH: `${cwd}:${process.env.PATH}`, IOS_SIMULATOR_UDID: 'selected',
                FAIL_BOOT: '', HANG: '', RESULT: '', ...env
            }
        });
        assert.ifError(result.error);
        return result;
    };
    return { cwd, read, run };
}

test('waits for boot readiness before exporting the target and installing the app', t => {
    const { run, cwd, read } = fixture(t);
    const failure = run(['boot', 'env'], { FAIL_BOOT: '1' });
    assert.equal(failure.status, 1);
    assert.match(failure.stderr, /exit=9[\s\S]*boot error/);
    assert.ok(!existsSync(path.join(cwd, 'env')));
    assert.equal(run(['boot', 'env']).status, 0);
    assert.equal(read('env'), 'IOS_SIMULATOR_UDID=selected\n');
    assert.equal(run(['install', 'Codec.app']).status, 0);
    assert.match(read('commands'), /simctl bootstatus selected -b\nsimctl list devices available -j\nsimctl install selected Codec.app/);
});

test('hung launch fails with a timestamp and the original timeout, without retrying', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { HANG: '1', SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /\[\d{4}-.*Z\] \[iOS\] Starting xcrun simctl launch/);
    assert.match(result.stderr, /Finished simctl launch .*signal=SIGKILL error=ETIMEDOUT/);
    assert.equal(read('commands').match(/simctl launch/g).length, 1);
});

test('a missing probe result collects diagnostics on the same simulator and fails', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { SHARPLINK_IOS_PROBE_ATTEMPTS: '1', SHARPLINK_IOS_PROBE_TIMEOUT_MS: '20' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /simulator log[\s\S]*probe timed out/);
    assert.match(read('commands'), /simctl spawn selected log show/);
    assert.doesNotMatch(read('commands'), /booted/);
});

test('a reported probe error fails immediately and cleanup cannot replace it', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { RESULT: '{"portableProbeError":"fixture error"}' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /iOS probe reported a failure: fixture error/);
    assert.equal(read('commands').match(/simctl launch/g).length, 1);
});

test('production writes wire bytes and a blocking verification persists its failure report', t => {
    const { run, read } = fixture(t);
    const corpus = {
        schemaVersion: 1, manifest: { schemaVersion: 1, cases: [{ id: 'case', wireFile: 'cases/a' }] },
        caseBytesBase64: { case: 'YQ==' }
    };
    assert.equal(run(produce, { RESULT: JSON.stringify(corpus) }).status, 0);
    assert.equal(read('corpus/cases/a'), 'a');
    const report = { schemaVersion: 1, results: [{ blocking: true }] };
    const result = run(['verify', 'corpus', 'out/report.json', ...produce.slice(2)], {
        RESULT: JSON.stringify(report)
    });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /launched verify/);
    assert.deepEqual(JSON.parse(read('out/report.json')), report);
});
