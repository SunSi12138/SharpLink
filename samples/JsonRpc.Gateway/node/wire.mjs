// Loopback only. Use node:http for the upgrade so both transports can send Authorization.
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { request } from 'node:http';
import { parseJson, stringifyJson } from './json.mjs';

const host = '127.0.0.1';
const port = Number(process.env.SHARPLINK_SAMPLE_PORT ?? 5088);
const token = process.env.SHARPLINK_SAMPLE_TOKEN;
const limit = 1024 * 1024;
const timeout = 8000;

export async function post(message, status = 200, authenticated = true) {
  assert(token, 'Set SHARPLINK_SAMPLE_TOKEN');
  const headers = { 'Content-Type': 'application/json' };
  if (authenticated) headers.Authorization = 'Bearer ' + token;
  const response = await fetch('http://' + host + ':' + port + '/rpc', {
    method: 'POST', headers, body: stringifyJson(message),
    redirect: 'error', signal: AbortSignal.timeout(timeout),
  });
  const data = await response.text();
  assert.equal(response.status, status);
  assert(Buffer.byteLength(data) <= limit);
  return data ? parseJson(data) : null;
}

export function websocket(path = '/rpc/ws') {
  assert(token, 'Set SHARPLINK_SAMPLE_TOKEN');
  const key = randomBytes(16).toString('base64');
  const accept = createHash('sha1').update(key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
  return new Promise((resolve, reject) => {
    const upgrade = request({
      host, port, path, agent: false,
      headers: {
        Connection: 'Upgrade', Upgrade: 'websocket', Authorization: 'Bearer ' + token,
        'Sec-WebSocket-Key': key, 'Sec-WebSocket-Version': '13',
      },
    });
    upgrade.setTimeout(timeout, () => upgrade.destroy(new Error('WebSocket upgrade timeout')));
    upgrade.on('error', reject);
    upgrade.on('response', response => {
      response.resume();
      reject(new Error('WebSocket HTTP status ' + response.statusCode));
    });
    upgrade.on('upgrade', (response, socket, head) => {
      if (response.statusCode !== 101 || response.headers['sec-websocket-accept'] !== accept) {
        socket.destroy();
        reject(new Error('WebSocket handshake mismatch'));
        return;
      }
      socket.setTimeout(timeout, () => socket.destroy(new Error('WebSocket timeout')));
      resolve(new Peer(socket, head));
    });
    upgrade.end();
  });
}

export class Peer {
  constructor(socket, head) {
    this.socket = socket;
    this.reader = socket[Symbol.asyncIterator]();
    this.buffer = head;
  }

  async read(size) {
    while (this.buffer.length < size) {
      const { value, done } = await this.reader.next();
      assert(!done, 'Unexpected end of WebSocket');
      this.buffer = Buffer.concat([this.buffer, value]);
    }
    const part = this.buffer.subarray(0, size);
    this.buffer = this.buffer.subarray(size);
    return part;
  }

  frame(opcode, data) {
    // A callback can finish after an unrelated RPC has returned and the caller has closed.
    if (opcode === 1 && this.closing) throw new Error('WebSocket closing');
    const size = data.length;
    assert(size <= limit);
    const prefix = size < 126 ? 2 : size <= 65535 ? 4 : 10;
    const frame = Buffer.alloc(prefix + 4 + size);
    frame[0] = 0x80 | opcode;
    frame[1] = 0x80 | (prefix === 2 ? size : prefix === 4 ? 126 : 127);
    if (prefix === 4) frame.writeUInt16BE(size, 2);
    if (prefix === 10) frame.writeBigUInt64BE(BigInt(size), 2);
    const mask = randomBytes(4);
    mask.copy(frame, prefix);
    for (let i = 0; i < size; i++) frame[prefix + 4 + i] = data[i] ^ mask[i % 4];
    this.socket.write(frame);
  }

  send(message) {
    this.frame(1, Buffer.from(stringifyJson(message)));
  }

  async receive() {
    if (this.closing) throw new Error('WebSocket closing');
    assert(!this.reading, 'Concurrent WebSocket reads');
    this.reading = this.readMessage();
    try {
      const message = await this.reading;
      if (this.closing) throw new Error('WebSocket closing');
      return message;
    } finally {
      this.reading = undefined;
    }
  }

  async readMessage() {
    const parts = [];
    let length = 0;
    while (true) {
      const [flags, short] = await this.read(2);
      const final = flags & 0x80;
      const opcode = flags & 15;
      assert(!(flags & 0x70 || short & 0x80), 'Unexpected server frame flags');
      let size = short;
      if (short === 126) size = (await this.read(2)).readUInt16BE();
      if (short === 127) size = Number((await this.read(8)).readBigUInt64BE());
      if (opcode >= 8) {
        assert(final && size <= 125);
        const control = await this.read(size);
        if (opcode === 8) {
          assert(this.closing && (!size || control.readUInt16BE() === 1000), 'Unexpected close');
          return;
        }
        assert(opcode === 9 || opcode === 10);
        if (opcode === 9) this.frame(10, control);
        continue;
      }
      assert(opcode === (parts.length ? 0 : 1), 'Expected a text message');
      length += size;
      assert(length <= limit);
      parts.push(await this.read(size));
      if (final) {
        const message = parseJson(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(parts)));
        const frames = Array.isArray(message) ? message : [message];
        assert(frames.length > 0);
        for (const frame of frames) assert.equal(frame.jsonrpc, '2.0');
        return message;
      }
    }
  }

  close() {
    return this.closing ??= this.finish();
  }

  async finish() {
    this.frame(8, Buffer.from([3, 232]));
    // A failed RPC may have stopped waiting without cancelling the socket read.
    // Let that reader consume the close frame, draining any data already in flight.
    if (this.reading) {
      let message = await this.reading;
      while (message !== undefined) message = await this.readMessage();
    } else {
      // Notifications can follow the last result before the peer sees our
      // close. An idle connection still has no outstanding response.
      for (let message; (message = await this.readMessage()) !== undefined;) {
        const frames = Array.isArray(message) ? message : [message];
        assert(frames.every(frame => typeof frame.method === 'string' && !('id' in frame)),
          'Expected a notification or WebSocket close');
      }
    }
  }
}
