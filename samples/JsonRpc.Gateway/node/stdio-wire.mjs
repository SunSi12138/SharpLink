import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { parseJson, stringifyJson } from './json.mjs';

const limit = 1024 * 1024;
const decoder = new TextDecoder('utf-8', { fatal: true });

class Stdio {
  constructor(child, framed) {
    this.reader = child.stdout[Symbol.asyncIterator]();
    this.writer = child.stdin;
    this.framed = framed;
    this.buffer = Buffer.alloc(0);
  }

  send(message) {
    const body = Buffer.from(stringifyJson(message));
    assert(body.length <= limit);
    const prefix = Buffer.from(`Content-Length: ${body.length}\r\n\r\n`);
    this.writer.write(Buffer.concat(this.framed ? [prefix, body] : [body, Buffer.from('\n')]));
  }

  async more() {
    const { value, done } = await this.reader.next();
    assert(!done, 'Unexpected end of stdio frame');
    this.buffer = Buffer.concat([this.buffer, value]);
  }

  take(size, skip = 0) {
    const part = this.buffer.subarray(0, size);
    this.buffer = this.buffer.subarray(size + skip);
    return part;
  }

  async until(separator, maxBytes) {
    while (true) {
      const index = this.buffer.indexOf(separator);
      if (index >= 0) {
        assert(index <= maxBytes, 'Oversized stdio frame');
        return this.take(index, separator.length);
      }
      assert(this.buffer.length < maxBytes + separator.length, 'Missing stdio delimiter');
      await this.more();
    }
  }

  async receive() {
    if (!this.framed) return parseJson(decoder.decode(await this.until('\n', limit)));
    const header = await this.until('\r\n\r\n', 8192 - 4);
    const match = /^Content-Length: ([1-9][0-9]*)$/.exec(header.toString('latin1'));
    assert(match, 'Expected a server Content-Length header');
    const size = Number(match[1]);
    assert(size <= limit, 'Oversized stdio body');
    while (this.buffer.length < size) await this.more();
    return parseJson(decoder.decode(this.take(size)));
  }

  async finish() {
    if (!this.writer.writableEnded) this.writer.end();
    assert.equal(this.buffer.length, 0);
    assert((await this.reader.next()).done, 'Unexpected trailing stdio data');
  }
}

export async function withGateway([mode, command, ...args], exercise) {
  assert(command && ['--stdio', '--stdio-content-length'].includes(mode), 'Specify framing and gateway command');
  const token = process.env.SHARPLINK_SAMPLE_TOKEN;
  assert(token, 'Set SHARPLINK_SAMPLE_TOKEN');
  const child = spawn(command, [...args, mode], {
    stdio: ['pipe', 'pipe', 'inherit'], env: { ...process.env, SHARPLINK_STDIO_TOKEN: token },
  });
  const closed = new Promise(resolve => child.once('close', resolve));
  const fail = error => child.stdout.destroy(error);
  child.on('error', fail);
  child.stdin.on('error', fail);
  const timeout = setTimeout(() => child.kill('SIGKILL'), 30_000);
  try {
    const wire = new Stdio(child, mode === '--stdio-content-length');
    await exercise(wire);
    await wire.finish();
    assert.equal(await closed, 0, 'Gateway failed to exit cleanly');
  } finally {
    clearTimeout(timeout);
    if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
    child.stdin.destroy();
    child.stdout.destroy();
    await closed;
  }
}
