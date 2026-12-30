import assert from 'node:assert/strict';
import { test } from 'node:test';
import { writeProbeInput } from './probe-input.mjs';

const text = JSON.stringify(['数据', 'x'.repeat(8192)]);
const data = Buffer.from(text);
const write = adb => writeProbeInput(adb, 'probe.app', 'files/input.json', text);

test('replace a partial Android input once and read it back before launch', async () => {
    const operations = [];
    await write((args, options) => {
        const operation = args.at(-2);
        operations.push(operation);
        if (operation === 'tee') {
            assert.deepEqual(options.input, data);
            return { status: operations.length === 1 ? 255 : 0 };
        }
        assert.equal(options.encoding, null);
        assert.ok(options.maxBuffer >= data.length);
        return { status: 0, stdout: data };
    });
    assert.deepEqual(operations, ['tee', 'tee', 'cat']);
});

test('reject a successful transfer with changed content, including a same-length change', async () => {
    for (const output of [data.subarray(0, 4096), Buffer.alloc(data.length)]) {
        await assert.rejects(write(() => ({ status: 0, stdout: output })), /differs after transfer/);
    }
});

test('fail closed when adb cannot write or read the private input', async () => {
    for (const [status, expectedCalls] of [[1, 1], [255, 2]]) {
        let calls = 0;
        await assert.rejects(write(() => {
            ++calls;
            return { status };
        }), /write failed/);
        assert.equal(calls, expectedCalls);
    }
    await assert.rejects(write(args => ({ status: args.at(-2) === 'cat' ? 255 : 0 })), /read failed/);
});
