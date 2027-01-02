import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const runner = fileURLToPath(new URL('./run-ios.mjs', import.meta.url));
const selected = '00000000-0000-0000-0000-000000000001';
const other = '00000000-0000-0000-0000-000000000002';
const containerCommand = `simctl get_app_container ${selected} com.sharplink.codeccompat.ios data\n`;
const launchCommand = `simctl launch --terminate-running-process ${selected} com.sharplink.codeccompat.ios`;
const terminateCommand = `simctl terminate ${selected} com.sharplink.codeccompat.ios`;
const owned = { IOS_SIMULATOR_UDID: selected, IOS_SIMULATOR_OWNED_UDID: selected };
const ownedEnv = `IOS_SIMULATOR_UDID=${selected}\nIOS_SIMULATOR_OWNED_UDID=${selected}\n`;
const produce = ['produce', 'corpus', 'revision', '11', 'net11.0-ios/iossimulator-arm64'];
const verify = ['verify', 'corpus', 'out/report.json', ...produce.slice(2)];
const identity = {
    schemaVersion: 1, sharpLinkCommit: 'revision', sdkVersion: '11', targetFramework: produce[4],
    os: 'ios', executionEnvironment: 'simulator', processArchitecture: 'arm64', runtimeFamily: 'CoreCLR'
};
const corpus = {
    schemaVersion: 1, manifest: { ...identity, cases: [{ id: 'case', wireFile: 'cases/a' }] },
    caseBytesBase64: { case: 'YQ==' }
};
const report = { schemaVersion: 1, consumer: identity, results: [{ blocking: false }] };

// Exercise the real CLI, including spawnSync's signal/timeout handling, without Xcode.
function fixture(t) {
    const cwd = mkdtempSync(path.join(tmpdir(), 'sharplink-ios-'));
    t.after(() => rmSync(cwd, { recursive: true, force: true }));
    writeFileSync(path.join(cwd, 'xcrun'), `#!/bin/sh
set -eu
echo "$*" >> commands
case "$2" in
    list)
        if [ -f booted ]; then echo "unexpected inventory after boot" >&2; exit 7; fi
        case "$LIST_MODE" in
            once|always)
                if [ "$LIST_MODE" = always ] || [ ! -f timed-out ]; then
                    : > timed-out
                    echo "stalled device inventory" >&2
                    exec sleep 10
                fi ;;
            error) echo "inventory unavailable" >&2; exit 6 ;;
            invalid) echo 'malformed'; exit 0 ;;
            running) echo '{"devices":{"iOS-27":[{"isAvailable":true,"name":"iPhone","udid":"${selected}","state":"Booted"}]}}'; exit 0 ;;
            missing) echo '{"devices":{"iOS-27":[]}}'; exit 0 ;;
            alias) echo '{"devices":{"iOS-27":[{"isAvailable":true,"name":"iPhone","udid":"booted"}]}}'; exit 0 ;;
        esac
        echo '{"devices":{"iOS-27":[
            {"isAvailable":true,"name":"iPhone","udid":"${selected}","state":"Shutdown"},
            {"isAvailable":true,"name":"iPhone","udid":"${other}","state":"Booted"}
        ]}}'
        ;;
    boot) if [ -n "$FAIL_START" ]; then echo "boot refused" >&2; exit 8; fi ;;
    shutdown) if [ -n "$HANG_SHUTDOWN" ]; then exec sleep 10; fi ;;
    bootstatus)
        if [ -n "$FAIL_BOOT" ]; then echo "boot error" >&2; exit 9; fi
        : > booted ;;
    install) if [ -n "$FAIL_INSTALL" ]; then echo "install error" >&2; exit 4; fi ;;
    get_app_container)
        case "$CONTAINER_MODE" in
            once|always|then-error)
                if [ "$CONTAINER_MODE" = always ] || [ ! -f container-timeout ]; then
                    : > container-timeout
                    echo "stalled data-container read" >&2
                    exec sleep 10
                fi ;;
        esac
        case "$CONTAINER_MODE" in
            error|then-error) echo "container unavailable" >&2; exit 5 ;;
            empty) ;;
            relative) echo "relative" ;;
            missing) echo "$PWD/absent" ;;
            file) echo "$PWD/commands" ;;
            *) echo "$PWD" ;;
        esac ;;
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
                ...process.env, PATH: `${cwd}:${process.env.PATH}`, GITHUB_ACTIONS: 'true',
                IOS_SIMULATOR_UDID: selected, IOS_SIMULATOR_OWNED_UDID: '',
                FAIL_START: '', FAIL_BOOT: '', FAIL_INSTALL: '', HANG_SHUTDOWN: '',
                LIST_MODE: '', CONTAINER_MODE: '', HANG: '', RESULT: '', ...env
            }
        });
        assert.ifError(result.error);
        return result;
    };
    return { cwd, read, run };
}

test('boot, install and both probes stay on the exported UDID without a post-boot inventory', t => {
    const { run, read } = fixture(t);
    assert.equal(run(['boot', 'env'], { IOS_SIMULATOR_UDID: '' }).status, 0);
    assert.equal(read('env'), ownedEnv);
    const env = Object.fromEntries(read('env').trim().split('\n').map(line => line.split('=')));
    assert.equal(run(['install', 'Codec.app'], env).status, 0);
    assert.equal(run(produce, { ...env, RESULT: JSON.stringify(corpus) }).status, 0);
    assert.equal(read('corpus/cases/a'), 'a');
    assert.equal(run(verify, { ...env, RESULT: JSON.stringify(report) }).status, 0);
    assert.deepEqual(JSON.parse(read('out/report.json')), report);
    assert.equal(run(['shutdown'], env).status, 0);
    const [inventory, boot, ready, install, ...commands] = read('commands').trim().split('\n');
    assert.equal(inventory, 'simctl list devices available -j');
    assert.equal(boot, `simctl boot ${selected}`);
    assert.equal(ready, `simctl bootstatus ${selected}`);
    assert.equal(install, `simctl install ${selected} Codec.app`);
    const probe = [containerCommand.trim(), launchCommand, terminateCommand];
    assert.deepEqual(commands, [...probe, ...probe, `simctl shutdown ${selected}`]);
});

test('an already booted simulator is never claimed or shut down', t => {
    const { run, read } = fixture(t);
    assert.equal(run(['boot', 'env'], { LIST_MODE: 'running' }).status, 0);
    assert.equal(read('env'), `IOS_SIMULATOR_UDID=${selected}\nIOS_SIMULATOR_OWNED_UDID=\n`);
    for (const env of [{}, { IOS_SIMULATOR_OWNED_UDID: other },
        { IOS_SIMULATOR_UDID: 'booted', IOS_SIMULATOR_OWNED_UDID: 'booted' }]) {
        assert.equal(run(['shutdown'], env).status, 1);
    }
    assert.equal(read('commands'), `simctl list devices available -j\nsimctl bootstatus ${selected}\n`);
});

test('a refused boot never grants permission to shut down the simulator', t => {
    const { run, read, cwd } = fixture(t);
    assert.equal(run(['boot', 'env'], { FAIL_START: '1' }).status, 1);
    assert.equal(read('commands'), `simctl list devices available -j\nsimctl boot ${selected}\n`);
    assert.ok(!existsSync(path.join(cwd, 'env')));
});

test('shutdown is bounded and never retried', t => {
    const { run, read } = fixture(t);
    const result = run(['shutdown'], { ...owned, HANG_SHUTDOWN: '1', SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Finished simctl shutdown .*error=ETIMEDOUT/);
    assert.equal(read('commands'), `simctl shutdown ${selected}\n`);
});

test('bootstatus failure cannot publish a target', t => {
    const { run, cwd, read } = fixture(t);
    const failure = run(['boot', 'env'], { FAIL_BOOT: '1' });
    assert.equal(failure.status, 1);
    assert.match(failure.stderr, /exit=9[\s\S]*boot error/);
    assert.equal(read('commands').match(/simctl bootstatus/g).length, 1);
    assert.ok(read('commands').endsWith(`simctl shutdown ${selected}\n`));
    assert.ok(!existsSync(path.join(cwd, 'env')));
});

for (const mode of ['once', 'always']) {
    test(`discovery hangs ${mode}: retry only the read and preserve timeout diagnostics`, t => {
        const { run, read, cwd } = fixture(t);
        const result = run(['boot', 'env'], { LIST_MODE: mode, SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250' });
        assert.equal(result.status, mode === 'once' ? 0 : 1);
        assert.match(result.stderr, /error=ETIMEDOUT[\s\S]*stalled device inventory[\s\S]*Retrying/);
        assert.equal(read('commands').match(/simctl list devices available -j/g).length, 2);
        assert.equal(read('commands').includes('bootstatus'), mode === 'once');
        if (mode === 'once') assert.equal(read('env'), ownedEnv);
        else assert.ok(!existsSync(path.join(cwd, 'env')));
    });
}

for (const mode of ['error', 'invalid', 'missing', 'alias']) {
    test(`inventory ${mode} fails immediately without exporting a simulator`, t => {
        const { run, read, cwd } = fixture(t);
        const result = run(['boot', 'env'], { LIST_MODE: mode });
        assert.equal(result.status, 1);
        assert.equal(read('commands'), 'simctl list devices available -j\n');
        assert.ok(!existsSync(path.join(cwd, 'env')));
    });
}

test('CI cannot silently select another booted simulator', t => {
    const { run, cwd } = fixture(t);
    for (const args of [['install', 'Codec.app'], produce, verify]) {
        const result = run(args, { IOS_SIMULATOR_UDID: args === produce ? 'booted' : '' });
        assert.equal(result.status, 1);
        assert.match(result.stderr, /Expected IOS_SIMULATOR_UDID/);
    }
    assert.ok(!existsSync(path.join(cwd, 'commands')));
});

test('install failure remains fatal and is never retried', t => {
    const { run, read } = fixture(t);
    const result = run(['install', 'Codec.app'], { FAIL_INSTALL: '1' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /exit=4[\s\S]*install error/);
    assert.equal(read('commands'), `simctl install ${selected} Codec.app\n`);
});

for (const args of [produce, verify]) {
    test(`${args[0]} retries only the timed-out container read on the pinned simulator`, t => {
        const { run, read } = fixture(t);
        if (args === verify) assert.equal(run(produce, { RESULT: JSON.stringify(corpus) }).status, 0);
        const before = args === verify ? read('commands').length : 0;
        const result = run(args, {
            CONTAINER_MODE: 'once', SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250',
            RESULT: JSON.stringify(args === produce ? corpus : report)
        });
        assert.equal(result.status, 0, result.stderr);
        assert.match(result.stderr, /error=ETIMEDOUT[\s\S]*stalled data-container read[\s\S]*Retrying/);
        const commands = read('commands').slice(before);
        assert.ok(commands.startsWith(containerCommand.repeat(2)));
        assert.equal(commands.match(/simctl get_app_container/g).length, 2);
        assert.equal(commands.match(/simctl launch/g).length, 1);
    });
}

for (const mode of ['always', 'then-error', 'error', 'empty', 'relative', 'missing', 'file']) {
    test(`container lookup ${mode} fails without launching the app`, t => {
        const { run, read, cwd } = fixture(t);
        const result = run(produce, { CONTAINER_MODE: mode, SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250' });
        assert.equal(result.status, 1);
        const attempts = mode === 'always' || mode === 'then-error' ? 2 : 1;
        assert.equal(read('commands'), containerCommand.repeat(attempts));
        if (mode === 'then-error') assert.match(result.stderr, /exit=5[\s\S]*container unavailable/);
        assert.ok(!existsSync(path.join(cwd, 'absent')));
    });
}

test('a local booted alias cannot be resolved again after a container timeout', t => {
    const { run, read } = fixture(t);
    const result = run(produce, {
        GITHUB_ACTIONS: 'false', IOS_SIMULATOR_UDID: '', CONTAINER_MODE: 'once',
        SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250'
    });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /error=ETIMEDOUT/);
    assert.equal(read('commands'), containerCommand.replace(selected, 'booted'));
});

test('hung launch fails with a timestamp and the original timeout, without retrying', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { HANG: '1', LIST_MODE: 'error', SHARPLINK_IOS_SIMCTL_TIMEOUT_MS: '250' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /\[\d{4}-.*Z\] \[iOS\] Starting xcrun simctl launch/);
    assert.match(result.stderr, /Finished simctl launch .*signal=SIGKILL error=ETIMEDOUT/);
    assert.match(result.stderr, /inventory unavailable/);
    assert.match(result.stderr, /simulator log[\s\S]*Simulator command failure: xcrun simctl launch .*error=ETIMEDOUT/);
    const commands = read('commands').trim().split('\n');
    assert.equal(commands.filter(command => command.startsWith('simctl launch ')).length, 1);
    assert.deepEqual(commands.slice(0, 2), [containerCommand.trim(), launchCommand]);
    assert.ok(commands[2].startsWith(`simctl spawn ${selected} log show`));
    assert.ok(commands[2].includes('eventMessage CONTAINS[c] "com.sharplink.codeccompat.ios"'));
    assert.equal(commands.at(-1), terminateCommand);
});

test('a missing result still triggers cleanup before retry and after the last attempt', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { SHARPLINK_IOS_PROBE_ATTEMPTS: '2', SHARPLINK_IOS_PROBE_TIMEOUT_MS: '20' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Retrying iOS simulator probe.*after timeout/);
    assert.equal(read('commands').match(/simctl spawn .* log show/g).length, 2);
    const lifecycle = read('commands').trim().split('\n').filter(command => /^simctl (launch|terminate) /.test(command));
    assert.deepEqual(lifecycle, [launchCommand, terminateCommand, launchCommand, terminateCommand]);
});

test('a stale result cannot hide a missing probe result and diagnostics stay on the selected simulator', t => {
    const { run, read, cwd } = fixture(t);
    mkdirSync(path.join(cwd, 'Documents'));
    writeFileSync(path.join(cwd, 'Documents/sharplink-result.json'), JSON.stringify(corpus));
    const result = run(produce, { SHARPLINK_IOS_PROBE_ATTEMPTS: '1', SHARPLINK_IOS_PROBE_TIMEOUT_MS: '20' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /simulator log[\s\S]*probe timed out/);
    assert.ok(read('commands').includes(`simctl spawn ${selected} log show`));
    assert.doesNotMatch(read('commands'), /booted/);
});

test('a reported probe error fails immediately and cleanup cannot replace it', t => {
    const { run, read } = fixture(t);
    const result = run(produce, { RESULT: '{"portableProbeError":"fixture error"}' });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /iOS probe reported a failure: fixture error/);
    assert.equal(read('commands').match(/simctl launch/g).length, 1);
});

test('mismatched or empty producer evidence cannot publish a corpus', t => {
    const { run, cwd } = fixture(t);
    for (const change of [{ sharpLinkCommit: 'old' }, { processArchitecture: 'x64' }, { cases: [] }]) {
        const evidence = { ...corpus, manifest: { ...corpus.manifest, ...change } };
        const result = run(produce, { RESULT: JSON.stringify(evidence) });
        assert.equal(result.status, 1);
        assert.match(result.stderr, /Unexpected iOS produce identity|Missing iOS produce evidence/);
        assert.ok(!existsSync(path.join(cwd, 'corpus')));
    }
});

test('verification rejects empty evidence and persists blocking reports', t => {
    const { run, read } = fixture(t);
    assert.equal(run(produce, { RESULT: JSON.stringify(corpus) }).status, 0);
    const empty = run(verify, { RESULT: JSON.stringify({ ...report, results: [] }) });
    assert.equal(empty.status, 1);
    assert.match(empty.stderr, /Missing iOS verify evidence/);
    const blocked = { ...report, results: [{ blocking: true }] };
    const result = run(verify, { RESULT: JSON.stringify(blocked) });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /launched verify/);
    assert.deepEqual(JSON.parse(read('out/report.json')), blocked);
});

const workflow = readFileSync(new URL('../../.github/workflows/codec-mobile-compatibility.yml', import.meta.url), 'utf8');
const iosJob = workflow.split('\n  ios-coreclr:\n')[1].split('\n  summary:\n')[0];

test('both iOS workflow steps can finish two slow attempts and cleanup within the job', () => {
    const minutes = text => Number(text.match(/timeout-minutes: (\d+)/)[1]);
    const step = name => minutes(iosJob.split(`- name: ${name}\n`)[1].split('- name:')[0]);
    const produce = step('Run iOS CoreCLR producer');
    const verify = step('Verify desktop and self edges on iOS CoreCLR');
    const seconds = 360 + 2 * (180 + 300 + 4 * 15 + 10) + 3;
    assert.ok(Math.min(produce, verify) * 60 > seconds);
    assert.ok(minutes(iosJob) > produce + verify + step('Boot an iOS simulator')
        + step('Install iOS CoreCLR producer') + step('Shut down the simulator booted by this job'));
});

// Run the workflow's actual Bash and Python against a temporary /Applications tree.
function xcodeFixture(t) {
    const { cwd: temp, read } = fixture(t);
    const cwd = realpathSync(temp);
    const apps = path.join(cwd, 'Applications');
    const xcodebuild = path.join(cwd, 'xcodebuild');
    mkdirSync(apps);
    writeFileSync(xcodebuild, `#!/bin/sh
set -eu
test "$1" = "-version"
echo "$DEVELOPER_DIR" >> inspected
printf 'Xcode %s\\nBuild version fixture\\n' "$(cat "$DEVELOPER_DIR/version")"
`, { mode: 0o755 });
    const source = iosJob.split('- name: Inspect the installed Xcode version\n')[1]
        .split('run: |\n')[1].split('\n      - name:')[0].replace(/^          /gm, '')
        .replaceAll('/Applications', apps).replaceAll('/usr/bin/xcodebuild', xcodebuild);
    function install(name, version) {
        const directory = path.join(apps, name + '.app', 'Contents', 'Developer');
        mkdirSync(directory, { recursive: true });
        writeFileSync(path.join(directory, 'version'), version);
        return directory;
    }
    function inspect(version) {
        writeFileSync(path.join(cwd, 'version'), version);
        writeFileSync(path.join(cwd, 'env'), '');
        writeFileSync(path.join(cwd, 'out'), '');
        return spawnSync('bash', ['-eo', 'pipefail', '-c', source], {
            cwd, encoding: 'utf8', timeout: 5000,
            env: { ...process.env, DEVELOPER_DIR: cwd, GITHUB_ENV: 'env', GITHUB_OUTPUT: 'out' }
        });
    }
    return { cwd, apps, read, install, inspect };
}

test('Xcode selection finds nondefault installations by measured version, preferring 27.2', t => {
    const { cwd, apps, read, install, inspect } = xcodeFixture(t);
    const old = install('Xcode_27.2', '27.1.99');
    const newer = install('Xcode_27.10', '27.10');
    const patch = install('Xcode_27.2.1', '27.2.1');
    symlinkSync(cwd, path.join(apps, 'Xcode_untrusted.app'));
    mkdirSync(path.join(cwd, 'Contents', 'Developer'), { recursive: true });
    const result = inspect('26.6');
    assert.equal(result.status, 0, result.stderr);
    assert.equal(read('out'), 'supported=true\n');
    assert.equal(read('env'), `DEVELOPER_DIR=${patch}\n`);
    assert.deepEqual(read('inspected').trim().split('\n').sort(), [cwd, old, newer, patch].sort());
    const exact = install('Xcode', '27.2');
    assert.equal(inspect('27.3').status, 0);
    assert.equal(read('env'), `DEVELOPER_DIR=${exact}\n`);
});

test('only measured old Xcodes reach the Intel prerequisite failure', t => {
    const { read, install, inspect } = xcodeFixture(t);
    install('Xcode_27', '27.1');
    assert.equal(inspect('26.6').status, 0);
    assert.equal(read('out'), 'supported=false\n');
    assert.equal(read('env'), '');
    assert.equal(inspect('28').status, 0);
    assert.equal(read('out'), 'supported=true\n');
    assert.equal(read('env'), '');
    assert.equal(inspect('27.x').status, 1);
    assert.equal(read('out'), '');
    install('Xcode_27.2', '27.x');
    assert.equal(inspect('26.6').status, 1);
    assert.equal(read('out'), '');
    assert.equal(read('env'), '');
});
