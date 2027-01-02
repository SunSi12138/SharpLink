import fs from 'node:fs/promises';
import { writeSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const bundleId = 'com.sharplink.codeccompat.ios';
const inputFileName = 'sharplink-input.json';
const resultFileName = 'sharplink-result.json';
const builtinRawCategory = 'builtin-semantic-raw';
const probeTimeoutMs = Number(process.env.SHARPLINK_IOS_PROBE_TIMEOUT_MS ?? 300_000);
const maxProbeAttempts = Number(process.env.SHARPLINK_IOS_PROBE_ATTEMPTS ?? 2);
const probeTimeoutCode = 'SHARPLINK_IOS_PROBE_TIMEOUT';
const simulator = process.env.IOS_SIMULATOR_UDID || 'booted';
const udidPattern = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const commandTimeoutMs = Number(process.env.SHARPLINK_IOS_SIMCTL_TIMEOUT_MS ?? 180_000);
if (!Number.isSafeInteger(commandTimeoutMs) || commandTimeoutMs < 1 || commandTimeoutMs > 180_000) {
    throw new Error('SHARPLINK_IOS_SIMCTL_TIMEOUT_MS must be between 1 and 180000.');
}

function trace(message) {
    // Flush before blocking in spawnSync, even when the runner pipes output to tee.
    writeSync(2, `[${new Date().toISOString()}] [iOS] ${message}\n`);
}

async function findManifestFiles(root) {
    const found = [];
    async function visit(directory) {
        for (const entry of await fs.readdir(directory, { withFileTypes: true })) {
            const fullPath = path.join(directory, entry.name);
            if (entry.isDirectory()) {
                await visit(fullPath);
            } else if (entry.isFile() && entry.name === 'manifest.json') {
                found.push(fullPath);
            }
        }
    }
    await visit(root);
    found.sort((left, right) => left.localeCompare(right));
    return found;
}

async function loadEnvelopes(root) {
    const manifestFiles = await findManifestFiles(root);
    if (manifestFiles.length === 0) {
        throw new Error(`No manifest.json files found under ${root}`);
    }

    const excludeBuiltinRaw = process.env.SHARPLINK_SKIP_BUILTIN_RAW === '1';
    const envelopes = [];
    for (const manifestFile of manifestFiles) {
        const originalManifest = JSON.parse(await fs.readFile(manifestFile, 'utf8'));
        if (originalManifest?.schemaVersion !== 1 || !Array.isArray(originalManifest?.cases)) {
            throw new Error(`Invalid portable manifest ${manifestFile}.`);
        }
        const cases = originalManifest.cases.filter(
            item => !excludeBuiltinRaw || item?.category !== builtinRawCategory);
        const manifest = { ...originalManifest, cases };
        const corpusRoot = path.dirname(manifestFile);
        const caseBytesBase64 = {};
        for (const item of cases) {
            const wirePath = path.join(corpusRoot, ...String(item.wireFile).split('/'));
            caseBytesBase64[item.id] = (await fs.readFile(wirePath)).toString('base64');
        }
        envelopes.push({ schemaVersion: 1, manifest, caseBytesBase64 });
    }
    return envelopes;
}

async function writeCorpus(envelope, outputDirectory) {
    if (envelope?.schemaVersion !== 1 || !envelope?.manifest || !envelope?.caseBytesBase64) {
        throw new Error('Portable producer output is not a corpus envelope.');
    }

    await fs.rm(outputDirectory, { recursive: true, force: true });
    await fs.mkdir(path.join(outputDirectory, 'cases'), { recursive: true });
    await fs.writeFile(
        path.join(outputDirectory, 'manifest.json'),
        JSON.stringify(envelope.manifest, null, 2) + '\n',
        'utf8');

    for (const item of envelope.manifest.cases ?? []) {
        const encoded = envelope.caseBytesBase64[item.id];
        if (typeof encoded !== 'string') {
            throw new Error(`Portable envelope is missing ${item.id}.`);
        }
        const wirePath = path.join(outputDirectory, ...String(item.wireFile).split('/'));
        await fs.mkdir(path.dirname(wirePath), { recursive: true });
        await fs.writeFile(wirePath, Buffer.from(encoded, 'base64'));
    }
}

function simctl(args, { env = process.env, timeout = commandTimeoutMs, optional = false } = {}) {
    const command = `xcrun simctl ${args.join(' ')}`;
    trace(`Starting ${command} (limit ${timeout} ms)`);
    const start = performance.now();
    const result = spawnSync('xcrun', ['simctl', ...args], {
        encoding: 'utf8', env, timeout, killSignal: 'SIGKILL'
    });
    const elapsed = Math.round(performance.now() - start);
    const status = `exit=${result.status} signal=${result.signal} error=${result.error?.code ?? 'none'}`;
    trace(`Finished simctl ${args[0]} in ${elapsed} ms (${status})`);
    if (result.error || result.status !== 0) {
        const failure = `${command} failed (${status}):\n${result.error?.message ?? ''}\n${result.stdout ?? ''}\n${result.stderr ?? ''}`;
        if (!optional) throw new Error(`Simulator command failure: ${failure}`, { cause: result.error });
        trace(`Best-effort ${failure}`);
    }
    return result.stdout ?? '';
}

function remainingMs(deadline, stage = 'boot') {
    const remaining = Math.floor(deadline - performance.now());
    if (remaining <= 0) throw new Error(`Simulator ${stage} time budget exhausted.`);
    return remaining;
}

function availableDevices(deadline) {
    const args = ['list', 'devices', 'available', '-j'];
    // Reserve half of this read's budget for one fresh xcrun process if it hangs.
    const timeout = Math.min(commandTimeoutMs, Math.ceil(remainingMs(deadline) / 2));
    let output;
    try {
        output = simctl(args, { timeout });
    } catch (error) {
        if (error.cause?.code !== 'ETIMEDOUT') throw error;
        trace(`${error.message}\nRetrying the timed-out device list once.`);
        output = simctl(args, { timeout: Math.min(commandTimeoutMs, remainingMs(deadline)) });
    }
    return JSON.parse(output).devices;
}

async function bootSimulator(envFile) {
    // The workflow allows five minutes. Reserve 15 s for setup and log collection.
    const start = performance.now();
    const deadline = start + 285_000;
    for (const [runtime, candidates] of Object.entries(availableDevices(start + 60_000))) {
        if (!runtime.includes('iOS')) continue;
        const phone = candidates.find(device => device.isAvailable && device.name?.startsWith('iPhone')
            && udidPattern.test(device.udid));
        if (!phone) continue;
        trace(`Selected ${phone.name} ${phone.udid} on ${runtime} (${phone.state})`);
        // bootstatus -b can reuse another process's device. Only a successful,
        // explicit boot of a stopped device gives this job permission to shut it down.
        const owned = phone.state === 'Shutdown';
        if (owned) simctl(['boot', phone.udid], { timeout: remainingMs(deadline) });
        try {
            const output = simctl(['bootstatus', phone.udid], { timeout: remainingMs(deadline) });
            trace(`bootstatus succeeded for ${phone.udid}: ${output.trim()}`);
            await fs.appendFile(envFile,
                `IOS_SIMULATOR_UDID=${phone.udid}\nIOS_SIMULATOR_OWNED_UDID=${owned ? phone.udid : ''}\n`);
        } catch (error) {
            if (owned) shutdown(phone.udid, true);
            throw error;
        }
        return;
    }
    throw new Error('No available iPhone simulator found.');
}

function shutdown(udid, optional = false) {
    simctl(['shutdown', udid], { timeout: Math.min(commandTimeoutMs, 10_000), optional });
}

function terminate() {
    // The app is normally absent before the first launch. Never mask a probe failure.
    simctl(['terminate', simulator, bundleId], { timeout: 10_000, optional: true });
}

function delay(milliseconds) {
    return new Promise(resolve => setTimeout(resolve, milliseconds));
}

async function waitForResult(resultPath, launchOutput) {
    const start = performance.now();
    let nextUpdate = 30_000;
    trace(`Waiting up to ${probeTimeoutMs} ms for ${resultPath}`);
    while (performance.now() - start < probeTimeoutMs) {
        try {
            const result = await fs.readFile(resultPath, 'utf8');
            trace(`Read probe result after ${Math.round(performance.now() - start)} ms`);
            return result;
        } catch (error) {
            if (error?.code !== 'ENOENT') throw error;
        }
        if (performance.now() - start >= nextUpdate) {
            trace(`Waiting for probe result after ${nextUpdate / 1000} s`);
            nextUpdate += 30_000;
        }
        await delay(250);
    }

    trace(`Probe result timed out after launch: ${launchOutput.trim()}`);
    collectDiagnostics();
    const error = new Error(
        `iOS simulator probe timed out after ${probeTimeoutMs} ms waiting for container result file.`);
    error.code = probeTimeoutCode;
    throw error;
}

function collectDiagnostics() {
    for (const args of [
        [
            'spawn', simulator, 'log', 'show',
            '--last', '5m',
            '--style', 'compact',
            '--predicate', 'process CONTAINS[c] "SharpLink" OR eventMessage CONTAINS[c] "SharpLink codec"'
                + ` OR eventMessage CONTAINS[c] "${bundleId}"`
        ],
        ['get_app_container', simulator, bundleId, 'app'],
        ['get_app_container', simulator, bundleId, 'data'],
        ['list', 'devices']
    ]) {
        trace(simctl(args, { timeout: 15_000, optional: true }));
    }
}

function validateProbeResult(parsed, mode, commit, sdkVersion, targetFramework) {
    const identity = mode === 'produce' ? parsed?.manifest : parsed?.consumer;
    const entries = mode === 'produce' ? identity?.cases : parsed?.results;
    const architecture = /\/iossimulator-(arm64|x64)$/.exec(targetFramework)?.[1];
    if (parsed?.schemaVersion !== 1 || identity?.schemaVersion !== 1 ||
        identity.sharpLinkCommit !== commit || identity.sdkVersion !== sdkVersion ||
        identity.targetFramework !== targetFramework || identity.os !== 'ios' ||
        identity.executionEnvironment !== 'simulator' ||
        (architecture && identity.processArchitecture !== architecture)) {
        throw new Error(`Unexpected iOS ${mode} identity for ${targetFramework} at ${commit} with SDK ${sdkVersion}.`);
    }
    if (!Array.isArray(entries) || entries.length === 0) {
        throw new Error(`Missing iOS ${mode} evidence.`);
    }
}

async function appDataContainer(deadline) {
    const args = ['get_app_container', simulator, bundleId, 'data'];
    // A hung process can take longer to exit than its timeout. Charge the actual
    // elapsed time before starting another read against the same concrete device.
    const lookup = () => simctl(args, {
        timeout: Math.min(commandTimeoutMs, remainingMs(deadline, 'data-container lookup'))
    }).trim();
    let container;
    try {
        container = lookup();
    } catch (error) {
        if (error.cause?.code !== 'ETIMEDOUT' || !udidPattern.test(simulator)) throw error;
        trace(`${error.message}\nRetrying the timed-out data-container lookup once for ${simulator}.`);
        container = lookup();
    }
    if (!container) throw new Error('simctl returned an empty iOS app data-container path.');
    if (!path.isAbsolute(container) || /[\r\n]/.test(container) || !(await fs.stat(container)).isDirectory()) {
        throw new Error(`Invalid iOS app data-container path: ${container}`);
    }
    return container;
}

async function runIos(mode, producerRoot, outputPath, commit, sdkVersion, targetFramework) {
    // Reserve the rest of the 27-minute step for both attempts, diagnostics and cleanup.
    const containerDeadline = performance.now() + 360_000;
    trace(`Starting ${mode} for ${targetFramework} on ${simulator}`);
    const input = mode === 'verify' ? JSON.stringify(await loadEnvelopes(producerRoot)) : null;

    const dataContainer = await appDataContainer(containerDeadline);
    const documentsDirectory = path.join(dataContainer, 'Documents');
    const inputPath = path.join(documentsDirectory, inputFileName);
    const resultPath = path.join(documentsDirectory, resultFileName);
    await fs.mkdir(documentsDirectory, { recursive: true });
    await fs.rm(inputPath, { force: true });

    const launchEnv = {
        ...process.env,
        SIMCTL_CHILD_SHARPLINK_MODE: mode,
        SIMCTL_CHILD_SHARPLINK_COMMIT: commit,
        SIMCTL_CHILD_SHARPLINK_SDK_VERSION: sdkVersion,
        SIMCTL_CHILD_SHARPLINK_TARGET_FRAMEWORK: targetFramework
    };

    let resultText;
    try {
        for (let attempt = 1; attempt <= maxProbeAttempts; attempt++) {
            // Launch already replaces a running process. Stop a timed-out probe before the retry delay.
            if (attempt > 1) {
                terminate();
                trace(`Retrying iOS simulator probe (${attempt}/${maxProbeAttempts}) after timeout.`);
                await delay(3_000);
            }

            await fs.rm(resultPath, { force: true });
            if (input !== null) await fs.writeFile(inputPath, input, 'utf8');
            let launchOutput;
            try {
                launchOutput = simctl(
                    ['launch', '--terminate-running-process', simulator, bundleId],
                    { env: launchEnv });
            } catch (error) {
                if (error.cause?.code === 'ETIMEDOUT') collectDiagnostics();
                throw error;
            }
            trace(`iOS simulator launch attempt ${attempt}/${maxProbeAttempts}: ${launchOutput.trim()}`);

            try {
                resultText = await waitForResult(resultPath, launchOutput);
                break;
            } catch (error) {
                if (error?.code !== probeTimeoutCode || attempt === maxProbeAttempts) {
                    throw error;
                }
                trace(error.message);
            }
        }

        if (resultText === undefined) {
            throw new Error('iOS simulator probe completed without a result.');
        }

        const parsed = JSON.parse(resultText);
        if (parsed?.portableProbeError) {
            throw new Error(`iOS probe reported a failure: ${parsed.portableProbeError}`);
        }
        validateProbeResult(parsed, mode, commit, sdkVersion, targetFramework);
        if (mode === 'produce') {
            await writeCorpus(parsed, outputPath);
            trace(`iOS simulator producer wrote ${parsed.manifest?.cases?.length ?? 0} fixtures for ${parsed.manifest?.platformTag}.`);
        } else {
            await fs.mkdir(path.dirname(outputPath), { recursive: true });
            await fs.writeFile(outputPath, JSON.stringify(parsed, null, 2) + '\n', 'utf8');
            const blocking = (parsed.results ?? []).filter(item => item.blocking).length;
            trace(`iOS simulator consumer verified ${parsed.results?.length ?? 0} entries; blocking failures: ${blocking}.`);
            if (blocking !== 0) process.exitCode = 1;
        }
    } finally {
        terminate();
    }
}

const [mode, ...args] = process.argv.slice(2);
try {
    if (process.env.GITHUB_ACTIONS === 'true' && ['install', 'produce', 'verify'].includes(mode)
        && !udidPattern.test(simulator)) {
        throw new Error('Expected IOS_SIMULATOR_UDID from the successful boot step.');
    }
    if (mode === 'boot' && args.length === 1) {
        await bootSimulator(args[0]);
    } else if (mode === 'shutdown' && args.length === 0) {
        if (!udidPattern.test(simulator) || simulator !== process.env.IOS_SIMULATOR_OWNED_UDID) {
            throw new Error('Refusing to shut down a simulator this job did not boot.');
        }
        shutdown(simulator);
    } else if (mode === 'install' && args.length === 1) {
        simctl(['install', simulator, args[0]], { timeout: 300_000 });
    } else if (mode === 'produce' && args.length === 4) {
        await runIos(mode, null, ...args);
    } else if (mode === 'verify' && args.length === 5) {
        await runIos(mode, ...args);
    } else {
        console.error('Usage: run-ios.mjs boot <github-env-file> | install <app> | shutdown');
        console.error('   or: run-ios.mjs produce <corpus-output> <commit> <sdk> <target-framework>');
        console.error('   or: run-ios.mjs verify <producer-root> <report-output> <commit> <sdk> <target-framework>');
        process.exitCode = 2;
    }
} catch (error) {
    trace(error.stack ?? error);
    process.exitCode = 1;
}
