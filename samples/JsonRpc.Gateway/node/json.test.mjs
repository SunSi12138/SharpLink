import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { parseJson, stringifyJson, supportsInt64 } from './json.mjs';
import { RpcClient } from './rpc.mjs';

test('safe integers, fractions, exponentials and numeric strings keep their JSON types', () => {
  const text = '[-9007199254740991,9007199254740991,0.5,1e-7,1e+100,"9007199254740993"]';
  assert.deepEqual(parseJson(text), JSON.parse(text));
  assert.equal(stringifyJson(parseJson(text)), text);
  assert.equal(stringifyJson([0n, -1n]), '[0,-1]');
  assert.throws(() => stringifyJson([Number.MAX_SAFE_INTEGER + 1]), /BigInt/);
  if (supportsInt64) {
    assert.deepEqual(parseJson('[9007199254740993.0,1E16,-1e16]'), [9007199254740992, 1e16, -1e16]);
  }
});

test('wide integers are exact JSON numbers or fail explicitly on older Node versions', () => {
  const text = '[-9223372036854775808,9223372036854775807,9007199254740993,18446744073709551615]';
  const values = [-9223372036854775808n, 9223372036854775807n, 9007199254740993n, 18446744073709551615n];
  if (!supportsInt64) {
    assert.throws(() => parseJson(text), /context.source and JSON.rawJSON/);
    assert.throws(() => stringifyJson(values), /context.source and JSON.rawJSON/);
    return;
  }
  assert.deepEqual(parseJson(text), values);
  assert.equal(stringifyJson(values), text);
  assert.throws(() => parseJson('18446744073709551616'), RangeError);
  assert.throws(() => stringifyJson(-9223372036854775809n), RangeError);
});

test('the portable schema fixture matches the binary UInt64 vector', async t => {
  const fixture = new URL('../../../test/SharpLink.UnitTests/Protocol/Vectors/schema-v3.json', import.meta.url);
  let text;
  try {
    text = await readFile(fixture, 'utf8');
  } catch (error) {
    if (error.code === 'ENOENT') return t.skip('Repository fixture unavailable in a standalone sample');
    throw error;
  }
  if (!supportsInt64) {
    assert.throws(() => parseJson(text), /context.source and JSON.rawJSON/);
    return;
  }
  const { schema, vectors } = parseJson(text);
  assert.equal(schema.contractId, -9007199254740993n);
  assert.equal(schema.methods[0].signatureHash, 18446744073709551615n);
  const item = vectors.find(vector => vector.name === 'uint64');
  assert.equal(item.value, Buffer.from(item.hex, 'hex').readBigUInt64LE());
  assert.equal(stringifyJson(item.value), '18364758544493064720');
});

test('callbacks echo the original ID and notifications never emit a reply', async () => {
  const literal = supportsInt64 ? '18446744073709551615' : '42';
  const ids = ['"s:9007199254740993"', '7'];
  if (supportsInt64) ids.push('9007199254740993');
  const base = '{"jsonrpc":"2.0","method":"Client.Echo","params":[' + literal + ']';
  const frames = ids.map(id => base + ',"id":' + id + '}');
  frames.push(base + '}');
  const sent = [];
  const peer = new RpcClient({
    receive: async () => parseJson(frames.shift()),
    send: message => sent.push(stringifyJson(message)),
  });
  const received = [];
  peer.on('Client.Echo', ([value]) => {
    received.push(value);
    return value;
  });
  while (frames.length) await peer.read();
  assert.deepEqual(received, Array(ids.length + 1).fill(supportsInt64 ? BigInt(literal) : 42));
  assert.deepEqual(sent, ids.map(id => '{"jsonrpc":"2.0","id":' + id + ',"result":' + literal + '}'));
});

test('an unencodable callback result sends one error and the peer can answer again', async () => {
  const first = supportsInt64 ? parseJson('1E16') : 1e16;
  const frames = [first, 5].map((value, i) => ({
    jsonrpc: '2.0', method: 'Client.Echo', id: 's:' + i, params: [value],
  }));
  const sent = [];
  const peer = new RpcClient({
    receive: async () => frames.shift(),
    send: message => sent.push(parseJson(stringifyJson(message))),
  });
  let completed = 0;
  peer.on('Client.Echo', ([value]) => value, () => completed++);
  await peer.read();
  await peer.read();
  assert.equal(completed, 1);
  assert.deepEqual(sent, [
    { jsonrpc: '2.0', id: 's:0', error: { code: -32603, message: 'Cannot encode callback result' } },
    { jsonrpc: '2.0', id: 's:1', result: 5 },
  ]);
  if (supportsInt64) assert.equal(stringifyJson(JSON.rawJSON((1e16).toExponential())), '1e+16');
});

test('a transport failure cannot trigger a second callback reply', async () => {
  let writes = 0;
  const failure = new RangeError('socket write failed');
  const peer = new RpcClient({
    receive: async () => ({ jsonrpc: '2.0', id: 's:1', method: 'Client.Ready' }),
    send: () => { writes++; throw failure; },
  });
  peer.on('Client.Ready', () => 42);
  await assert.rejects(peer.read(), error => error === failure);
  assert.equal(writes, 1);
});
