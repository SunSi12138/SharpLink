import { setTimeout as delay } from 'node:timers/promises';

// The app is stopped. Replacing its input is safe until the activity launches.
// adb can lose the shell during a write. Never rerun the codec probe itself.
export async function writeProbeInput(adbTry, packageName, file, text) {
    const input = Buffer.from(text, 'utf8');
    const shell = ['shell', '-T', 'run-as', packageName];
    for (let attempt = 0; attempt < 2; ++attempt) {
        const write = adbTry([...shell, 'tee', file], {
            input, stdio: ['pipe', 'ignore', 'pipe'], timeout: 60_000
        });
        if (write.status === 255 && attempt === 0) {
            console.warn('Android input transfer exited 255. Replacing the file before starting the activity.');
            await delay(250);
            continue;
        }
        requireSuccess(write, 'write');
        const read = adbTry([...shell, 'cat', file], {
            encoding: null, maxBuffer: input.byteLength + 4096, timeout: 60_000
        });
        requireSuccess(read, 'read');
        if (!input.equals(read.stdout))
            throw new Error(`Android input differs after transfer (expected ${input.length} bytes, read ${read.stdout.length}).`);
        return;
    }
}

function requireSuccess(result, action) {
    if (result.error) throw result.error;
    if (result.status !== 0)
        throw new Error(`Android input ${action} failed (${result.status ?? result.signal}): ${result.stderr ?? ''}`);
}
