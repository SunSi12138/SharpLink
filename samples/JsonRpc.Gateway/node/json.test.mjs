import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { parseJson, stringifyJson, supportsInt64 } from './json.mjs';
import { RpcClient } from './rpc.mjs';
import { Peer } from './wire.mjs';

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

const capabilities = { extensions: ['streams/1'], maxActiveStreams: 2, maxItemBytes: 1024, window: 1 };
const response = (id, result) => ({ jsonrpc: '2.0', id, result });
const control = (event, params) => ({
  jsonrpc: '2.0', method: '$/stream/' + event, params: { call: 'd:1', ...params },
});
const accepted = control('accepted', { inputCredit: {} });
const item = control('item', { slot: '$out', seq: 0, data: 110 });
const complete = control('complete', { slot: '$out', count: 1 });
const cancelled = { jsonrpc: '2.0', id: 2, error: { code: -32001, message: 'Cancelled' } };
const terminal = response(2, { call: 'd:1', count: 1 });

function streamPeer(...messages) {
  const sent = [];
  const incoming = [response(1, capabilities), ...messages];
  const peer = new RpcClient({
    receive: async () => {
      assert(incoming.length, 'Unexpected extra read');
      return incoming.shift();
    },
    send: frame => sent.push(frame),
  });
  return { peer, sent, incoming };
}

test('a nested callback can read accepted and an item while awaiting a unary reply', async () => {
  const callback = { jsonrpc: '2.0', id: 's:1', method: 'Client.Discount', params: { subtotal: 750 } };
  const { peer, sent, incoming } = streamPeer(callback, accepted, item, response(3, 375), complete, terminal);
  peer.on('Client.Discount', ({ subtotal }) => peer.call('IQuotes.TotalAsync', [1, subtotal / 2]));
  const prices = peer.stream('IQuotes.WatchAsync', [110, 1]);
  assert.deepEqual(await prices.next(), { value: 110, done: false });
  assert.equal((await prices.next()).done, true);
  assert.deepEqual(sent, [
    { jsonrpc: '2.0', id: 1, method: 'sharplink.capabilities', params: capabilities },
    { jsonrpc: '2.0', id: 2, method: 'IQuotes.WatchAsync', params: [110, 1],
      _meta: { streams: { version: 1, call: 'd:1', inputs: [], outputCredit: 1 } } },
    { jsonrpc: '2.0', id: 3, method: 'IQuotes.TotalAsync', params: [1, 375] },
    response('s:1', 375),
    control('credit', { slot: '$out', credit: 1 }),
  ]);
  assert.equal(incoming.length, 0);
  assert.equal(peer.pending.size, 0);
  assert.equal(peer.streams.size, 0);
});

test('output is bounded by credit and a matching half-close precedes the sole successful result', async () => {
  for (const [frames, message] of [
    [[item], /before acceptance/],
    [[accepted, accepted], /Unexpected stream acceptance/],
    [[accepted, control('item', { slot: '$out', seq: 1, data: 110 })], /sequence/],
    [[accepted, complete], /count/],
    [[accepted, item, terminal], /matching output/],
    [[accepted, item, complete, response(2, { call: 'd:1', count: 2 })], /matching output/],
  ]) {
    const open = !('id' in frames.at(-1));
    const { peer, sent, incoming } = streamPeer(...frames, ...(open ? [cancelled] : []));
    await assert.rejects(async () => {
      for await (const price of peer.stream('IQuotes.WatchAsync', [110, 1])) assert.equal(price, 110);
    }, message);
    assert.equal(incoming.length, 0);
    assert.deepEqual(sent.filter(m => m.method === '$/stream/cancel'), open ? [control('cancel')] : []);
    assert.equal(peer.pending.size, 0);
    assert.equal(peer.streams.size, 0);
  }
});

test('stopping a consumer cancels by call and drains the original request ID', async () => {
  const { peer, sent, incoming } = streamPeer(accepted, item, cancelled, response(3, 42));
  for await (const price of peer.stream('IQuotes.WatchAsync', [110, 3])) {
    assert.equal(price, 110);
    break;
  }
  assert.equal(incoming.length, 1);
  assert.deepEqual(sent.at(-1), control('cancel'));
  assert.equal(peer.pending.size, 0);
  assert.equal(peer.streams.size, 0);
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
});

test('oversized inputs fail before opening, and later mutations cancel once and drain', async () => {
  const oversized = 'x'.repeat(capabilities.maxItemBytes);
  const invalid = streamPeer();
  await assert.rejects(invalid.peer.upload('IMath.Sum', {}, { x: [1, oversized], y: [] }), /negotiated size/);
  assert.deepEqual(invalid.sent.map(m => m.method), ['sharplink.capabilities']);
  assert.equal(invalid.peer.pending.size, 0);
  assert.equal(invalid.peer.streams.size, 0);

  const credit = control('credit', { slot: 'x', credit: 1 });
  for (const [after, mutate, reason, completed] of [
    ['item', inputs => { inputs.x[1] = oversized; }, /negotiated size/, true],
    ['item', inputs => { inputs.x.length = 0; }, /sent prefix/, false],
    ['complete', inputs => { inputs.x.length = 0; }, /sent prefix/, true],
    ['complete', inputs => { inputs.x = {}; }, /finite input array/, true],
    ['complete', inputs => { delete inputs.x; }, /finite input array/, true],
  ]) {
    const { peer, sent, incoming } = streamPeer(
      control('accepted', { inputCredit: { x: 1, y: 1 } }), credit, credit, cancelled, response(3, 42));
    const inputs = { x: [1, 2], y: [] };
    peer.transport.send = frame => {
      sent.push(frame);
      if (frame.method === '$/stream/' + after) mutate(inputs);
    };
    await assert.rejects(peer.upload('IMath.Sum', {}, inputs), reason);
    const expected = [control('item', { slot: 'x', seq: 0, data: 1 })];
    if (completed) expected.push(control('complete', { slot: 'y', count: 0 }));
    assert.deepEqual(sent.slice(2), [...expected, control('cancel')]);
    assert.equal(incoming.length, 1);
    assert.equal(peer.pending.size, 0);
    assert.equal(peer.streams.size, 0);
    assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  }
});

test('an upload transport failure cannot trigger cancellation or a second read', async () => {
  for (const event of ['item', 'complete']) {
    const { peer, sent } = streamPeer(control('accepted', { inputCredit: { x: 1 } }));
    const failure = new RangeError('socket write failed');
    peer.transport.send = frame => {
      sent.push(frame);
      if (frame.method === '$/stream/' + event) throw failure;
    };
    await assert.rejects(peer.upload('IMath.Sum', {}, { x: [1] }), error => error === failure);
    const expected = [control('item', { slot: 'x', seq: 0, data: 1 })];
    if (event === 'complete') expected.push(control('complete', { slot: 'x', count: 1 }));
    assert.deepEqual(sent.slice(2), expected);
    assert.equal(peer.pending.size, 0);
    assert.equal(peer.streams.size, 0);
  }
});

test('a callback can reuse an in-flight quote while the reader enforces callback capacity', async () => {
  const incoming = [
    { jsonrpc: '2.0', id: 's:1', method: 'Client.Discount', params: { subtotal: 750 } },
    { jsonrpc: '2.0', id: 's:2', method: 'Client.Discount', params: { subtotal: 500 } },
    response(1, 375),
  ];
  const replies = [];
  let reply;
  const discountResult = new Promise(resolve => { reply = resolve; });
  let reading = false;
  let calls = 0;
  const peer = new RpcClient({
    async receive() {
      assert(!reading, 'Concurrent transport reads');
      reading = true;
      await Promise.resolve();
      const message = incoming.shift() ?? await discountResult;
      reading = false;
      return message;
    },
    send(message) {
      if ('method' in message) return;
      replies.push(message);
      if (message.id === 's:1') reply(response(2, message.result));
    },
  }, 1);
  const price = peer.call('IQuotes.TotalAsync', [1, 375]);
  peer.on('Client.Discount', () => {
    calls++;
    return price;
  });
  const discount = peer.call('IQuotes.DiscountAsync', [750]);
  // All three frames are queued. Let the reader run without any timing assumptions.
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(incoming.length, 0, 'The callback blocked the quote it needs');
  assert.deepEqual(await Promise.all([price, discount]), [375, 375]);
  assert.deepEqual(replies, [
    { jsonrpc: '2.0', id: 's:2', error: { code: -32004, message: 'Too many callbacks' } },
    response('s:1', 375),
  ]);
  assert.equal(calls, 1);
  assert.equal(peer.activeCallbacks, 0);
  assert.equal(peer.pending.size, 0);
});

test('a failed callback write wakes callers even while the next transport read is pending', async () => {
  const failure = new Error('callback write failed');
  const incoming = [{ jsonrpc: '2.0', id: 's:1', method: 'Client.Ready', params: {} }, response(1, 42)];
  let writes = 0;
  const peer = new RpcClient({
    receive: async () => incoming.shift() ?? new Promise(() => {}),
    send(message) {
      if ('method' in message) return;
      writes++;
      throw failure;
    },
  });
  const price = peer.call('IQuotes.TotalAsync', [6, 7]);
  peer.on('Client.Ready', async () => {
    await price;
    await new Promise(resolve => setImmediate(resolve));
  });
  const waiting = peer.call('IQuotes.WaitAsync', []);
  const outcome = assert.rejects(waiting, error => error === failure);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(incoming.length, 0, 'The callback blocked the quote it needs');
  assert.equal(await price, 42);
  await outcome;
  assert.equal(writes, 1);
  assert.equal(peer.activeCallbacks, 0);
  assert.equal(peer.pending.size, 0);
});

// Exercise the sample's real frame reader/writer with an in-memory socket.
function closingSocket(...messages) {
  const head = Buffer.concat(messages.map(message => {
    const data = Buffer.from(stringifyJson(message));
    assert(data.length < 126);
    return Buffer.concat([Buffer.from([0x81, data.length]), data]);
  }));
  let acknowledge;
  const ack = new Promise(resolve => { acknowledge = resolve; });
  const writes = [];
  let reading = false;
  const socket = {
    [Symbol.asyncIterator]() { return this; },
    async next() {
      assert(!reading, 'Concurrent WebSocket reads');
      reading = true;
      await ack;
      reading = false;
      return { value: Buffer.from([0x88, 2, 3, 232]), done: false };
    },
    get reading() { return reading; },
    write(frame) {
      const opcode = frame[0] & 15;
      if (opcode === 1 && this.failure) throw this.failure;
      writes.push(opcode);
      if (opcode === 8) acknowledge();
    },
  };
  return { ws: new Peer(socket, head), writes };
}

const ready = { jsonrpc: '2.0', id: 's:1', method: 'Client.Ready' };

test('WebSocket close reuses the transport read left by a failed callback write', async () => {
  const { ws, writes } = closingSocket(ready);
  const peer = new RpcClient(ws);
  const failure = new Error('callback write failed');
  peer.on('Client.Ready', async () => {
    await new Promise(resolve => setImmediate(resolve));
    ws.socket.failure = failure;
    return true;
  });
  await assert.rejects(peer.call('IQuotes.WaitAsync', []), error => error === failure);
  assert(ws.socket.reading);
  await ws.close();
  assert(!ws.socket.reading);
  assert.deepEqual(writes, [1, 8]);
});

test('a delayed callback cannot write a text frame after WebSocket close', async () => {
  const { ws, writes } = closingSocket(ready, response(1, 42));
  const peer = new RpcClient(ws);
  let finish;
  let replied = false;
  peer.on('Client.Ready', () => new Promise(resolve => { finish = resolve; }), () => { replied = true; });
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  assert.equal(peer.activeCallbacks, 1);
  await ws.close();
  finish(true);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(peer.activeCallbacks, 0);
  assert.deepEqual(writes, [1, 8]);
  assert.equal(replied, false);
});

test('closing a WebSocket interrupts pending RPCs and sends a single close frame', async () => {
  const { ws, writes } = closingSocket();
  const peer = new RpcClient(ws);
  const outcome = assert.rejects(peer.call('IQuotes.WaitAsync', []), /WebSocket closing/);
  assert(ws.socket.reading);
  await Promise.all([ws.close(), ws.close(), outcome]);
  assert.equal(peer.pending.size, 0);
  assert.deepEqual(writes, [1, 8]);
});

test('a successful final item can win against cancellation without restarting an input', async () => {
  for (const tail of [[complete, terminal], [cancelled], [terminal]]) {
    const { peer, sent, incoming } = streamPeer(control('accepted', { inputCredit: { x: 1 } }),
      item, control('credit', { slot: 'x', credit: 1 }), control('stop', { slot: 'x' }),
      ...tail, response(3, 42));
    const output = peer.stream('IMath.Double', {}, { x: [55, 56] });
    assert.deepEqual(await output.next(), { value: 110, done: false });
    if (tail[0] === terminal) await assert.rejects(output.return(), /matching output/);
    else assert((await output.return()).done);
    assert.deepEqual(sent.slice(2), [control('item', { slot: 'x', seq: 0, data: 55 }), control('cancel')]);
    assert.equal(peer.pending.size, 0);
    assert.equal(peer.streams.size, 0);
    assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
    assert.equal(incoming.length, 0);
  }
});

test('closing an idle WebSocket drains in-flight notifications before the close acknowledgement', async () => {
  const notification = { jsonrpc: '2.0', method: 'Client.Accepted', params: { cents: 375 } };
  const { ws, writes } = closingSocket(response(1, 42), notification, notification);
  const peer = new RpcClient(ws);
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  await Promise.all([ws.close(), ws.close()]);
  assert.deepEqual(writes, [1, 8]);
  assert.equal(ws.buffer.length, 0);
});

test('a notification cannot take a callback permit or hide a cancellation', async () => {
  const notice = { jsonrpc: '2.0', method: 'Client.Accepted' };
  const cancel = { jsonrpc: '2.0', method: '$/cancelRequest', params: { id: ready.id } };
  const incoming = [ready, notice, notice, cancel, response(1, 42), notice, response(2, 43)];
  const sent = [];
  const peer = new RpcClient({ send: message => sent.push(message), receive: async () => incoming.shift() }, 1);
  let finish;
  const wait = new Promise(resolve => { finish = resolve; });
  let calls = 0;
  let cancellation;
  peer.on('Client.Ready', () => wait);
  peer.on('Client.Accepted', async () => {
    calls++;
    if (calls === 1) await wait;
    else throw new Error('Notification handler failed');
  });
  peer.on('$/cancelRequest', ({ id }) => {
    cancellation = id;
    finish(true);
  });
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  assert.equal(cancellation, ready.id);
  assert.equal(await peer.call('IQuotes.TotalAsync', [1, 43]), 43);
  assert.equal(calls, 2);
  assert.deepEqual(sent.filter(m => !m.method), [response(ready.id, true)]);
  assert.deepEqual(peer.notifications, { active: 0, dropped: 1, failed: 1 });
  assert.deepEqual(peer.cancellations, { active: 0, dropped: 0, failed: 0 });
  assert.equal(peer.activeCallbacks, 0);
  assert.equal(peer.pending.size, 0);
});

test('an idle WebSocket still rejects an unexpected result while closing', async () => {
  const { ws } = closingSocket(response(1, 42), response(1, 42));
  const peer = new RpcClient(ws);
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  await assert.rejects(ws.close(), /notification or WebSocket close/);
});

test('stream limits use the original UTF-8 value including escapes and spaces', async () => {
  for (const [raw, size] of [
    [JSON.stringify(Array(180).fill(true)), 901],
    ['["' + '价'.repeat(340) + '"]', 1024],
    ['[ "' + '价'.repeat(340) + '"]', 1025],
    ['"' + '\\u0061'.repeat(171) + '"', 1028],
    [JSON.stringify({ text: '"data": "not a member", ]}', nested: [1, 2] }), 56],
  ]) {
    assert.equal(Buffer.byteLength(raw), size);
    const message = parseJson('{"jsonrpc":"2.0","meta":{"params":{"data":7}},"method":"$/stream/item",' +
      '"params":{"slot":"$out","seq":0,"extra":{"data":8},"d\\u0061ta":  ' + raw + '  ,"call":"d:1"}}');
    const tail = size > 1024 ? [cancelled] : [complete, terminal];
    const { peer, sent, incoming } = streamPeer(accepted, message, ...tail, response(3, 42));
    const items = peer.stream('Example.Values', []);
    if (size > 1024) {
      await assert.rejects(items.next(), /exceeds negotiated size/);
      assert.deepEqual(sent.slice(2), [control('cancel')]);
    } else {
      assert.deepEqual(await items.next(), { done: false, value: JSON.parse(raw) });
      assert((await items.next()).done);
    }
    assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
    assert.equal(incoming.length, 0);
  }
});
