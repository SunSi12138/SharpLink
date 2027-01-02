import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { withGateway } from './stdio-wire.mjs';

async function replayDouble(wire) {
  const limits = { extensions: ['streams/1'], maxActiveStreams: 2, maxItemBytes: 1024, window: 1 };
  wire.send({ jsonrpc: '2.0', id: 16, method: 'sharplink.capabilities', params: limits });
  assert.deepEqual(await wire.receive(), { jsonrpc: '2.0', id: 16, result: limits });
  const text = await readFile(new URL('../double.jsonl', import.meta.url), 'utf8');
  const steps = text.trimEnd().split(/\r?\n/);
  assert.equal(steps.length, 9);
  for (const [index, line] of steps.entries()) {
    const expected = JSON.parse(line);
    if ([1, 3, 5, 7].includes(index + 1)) wire.send(expected);
    else assert.deepEqual(await wire.receive(), expected, `RFC-523 step ${index + 1}`);
  }
}

export async function exercise(wire) {
  const jsonrpc = '2.0';
  const request = (id, method, params, streams) => wire.send({
    jsonrpc, id, method, params, ...(streams ? { _meta: { streams } } : {}),
  });
  const send = (event, call, fields) => wire.send({
    jsonrpc, method: '$/stream/' + event, params: { call, ...fields },
  });
  const read = async (event, call, fields) => assert.deepEqual(await wire.receive(), {
    jsonrpc, method: '$/stream/' + event, params: { call, ...fields },
  });
  const result = async (id, value) => assert.deepEqual(await wire.receive(), { jsonrpc, id, result: value });
  const drain = async call => {
    // A terminal reply can precede physical disposal. Only the probe may remain.
    const id = 'drain-' + call;
    request(id, 'IMath.WaitForDrainAsync', {});
    await result(id, 1);
  };

  wire.send([]);
  const invalid = await wire.receive();
  assert.equal(invalid.id, null);
  assert.equal(invalid.error.code, -32600);
  wire.send([false, { jsonrpc, id: null, method: 'IQuotes.TotalAsync', params: [6, 7] },
    { jsonrpc, method: 'IQuotes.Missing', params: [] }]);
  const mixed = await wire.receive();
  assert.equal(mixed.length, 2);
  assert(mixed.every(reply => reply.id === null));
  assert.equal(mixed.find(reply => 'result' in reply).result, 42);
  assert.equal(mixed.find(reply => 'error' in reply).error.code, -32600);
  wire.send([
    { jsonrpc, id: '1', method: 'IQuotes.TotalAsync', params: [6, 7] },
    { jsonrpc, method: 'IQuotes.MarkAsync', params: [8] },
    { jsonrpc, id: 1, method: 'IQuotes.TotalAsync', params: { units: 7, cents: 3 } },
  ]);
  const batch = await wire.receive();
  assert.equal(batch.length, 2, JSON.stringify(batch));
  assert.ok(batch.every(reply => 'result' in reply && 'id' in reply), JSON.stringify(batch));
  assert.deepEqual(new Map(batch.map(r => [r.id, r.result])), new Map([['1', 42], [1, 21]]));
  const limits = { extensions: ['streams/1'], maxActiveStreams: 2, maxItemBytes: 1024, window: 1 };
  const attempted = { jsonrpc, id: 15, method: 'IMath.Double', params: {},
    _meta: { streams: { version: 1, call: 'd:1', inputs: ['x'], outputCredit: 1 } } };
  wire.send(attempted);
  const denied = await wire.receive();
  assert.deepEqual([denied.id, denied.error.code], [15, -32601]);
  request(16, 'sharplink.capabilities', limits);
  await result(16, limits);
  wire.send([attempted]);
  const replies = await wire.receive();
  assert.equal(replies.length, 1);
  assert.deepEqual([replies[0].id, replies[0].error.code], [15, -32601]);

  const streams = { version: 1, call: 'd:7', inputs: ['x'], outputCredit: 1 };
  request(17, 'IMath.Double', {}, streams);
  await read('accepted', 'd:7', { inputCredit: { x: 1 } });
  send('item', 'd:7', { slot: 'x', seq: 0, data: 3 });
  await read('item', 'd:7', { slot: '$out', seq: 0, data: 6 });
  await read('credit', 'd:7', { slot: 'x', credit: 1 });
  request(2, 'IQuotes.TotalAsync', [6, 7]);
  await result(2, 42);
  send('credit', 'd:7', { slot: '$out', credit: 1 });
  send('complete', 'd:7', { slot: 'x', count: 1 });
  await read('complete', 'd:7', { slot: '$out', count: 1 });
  await result(17, { call: 'd:7', count: 1 });

  request(18, 'IMath.Sum', {}, { version: 1, call: 'd:8', inputs: ['y', 'x'] });
  await read('accepted', 'd:8', { inputCredit: { x: 1, y: 1 } });
  send('item', 'd:8', { slot: 'y', seq: 0, data: 22 });
  send('complete', 'd:8', { slot: 'y', count: 1 });
  send('item', 'd:8', { slot: 'x', seq: 0, data: 20 });
  await read('credit', 'd:8', { slot: 'x', credit: 1 });
  send('complete', 'd:8', { slot: 'x', count: 1 });
  await result(18, 42);

  request(19, 'IMath.Reverse', {});
  const opening = await wire.receive();
  assert.equal(opening.method, 'PeerMath.Double');
  assert.deepEqual(opening._meta.streams, { ...streams, call: 'l:1' });
  send('accepted', 'l:1', { inputCredit: { x: 1 } });
  await read('item', 'l:1', { slot: 'x', seq: 0, data: 3 });
  await read('complete', 'l:1', { slot: 'x', count: 1 });
  send('item', 'l:1', { slot: '$out', seq: 0, data: 6 });
  await read('credit', 'l:1', { slot: '$out', credit: 1 });
  send('complete', 'l:1', { slot: '$out', count: 1 });
  wire.send({ jsonrpc, id: opening.id, result: { call: 'l:1', count: 1 } });
  await result(19, 6);

  // Withhold x credit until y has independently completed.
  request('sum', 'IMath.ReverseSum', {});
  const sum = await wire.receive();
  assert.equal(sum.method, 'PeerMath.Sum');
  assert.deepEqual(sum._meta.streams, { version: 1, call: 'l:2', inputs: ['x', 'y'] });
  send('accepted', 'l:2', { inputCredit: { x: 1, y: 1 } });
  const frames = [await wire.receive(), await wire.receive(), await wire.receive()];
  const x = frames.find(m => m.params.slot === 'x');
  const y = frames.filter(m => m.params.slot === 'y');
  const expected = (event, slot, fields) => ({
    jsonrpc, method: '$/stream/' + event, params: { call: 'l:2', slot, ...fields },
  });
  assert.deepEqual(x, expected('item', 'x', { seq: 0, data: 12 }));
  assert.deepEqual(y, [expected('item', 'y', { seq: 0, data: 22 }), expected('complete', 'y', { count: 1 })]);
  send('credit', 'l:2', { slot: 'x', credit: 1 });
  const second = await wire.receive();
  assert.deepEqual(second, expected('item', 'x', { seq: 1, data: 8 }));
  await read('complete', 'l:2', { slot: 'x', count: 2 });
  wire.send({ jsonrpc, id: sum.id, result: x.params.data + second.params.data + y[0].params.data });
  await result('sum', 42);

  function cancelled(reply, id) {
    assert.equal(reply.jsonrpc, jsonrpc);
    assert(!('method' in reply));
    assert.equal(reply.id, id);
    assert(!('result' in reply));
    assert.equal(reply.error.code, -32001);
    assert.equal(reply.error.data.code, 'Cancelled');
  }

  // Cancel before reading accepted. It may already be in flight.
  request(21, 'IMath.Double', {}, { ...streams, call: 'd:9' });
  send('cancel', 'd:9');
  let reply = await wire.receive();
  if (reply.method === '$/stream/accepted') {
    assert.deepEqual(reply, { jsonrpc, method: '$/stream/accepted', params: { call: 'd:9', inputCredit: { x: 1 } } });
    reply = await wire.receive();
  }
  cancelled(reply, 21);
  await drain('d:9');

  // The first output exhausted its credit. Leave a second input waiting for output.
  request(22, 'IMath.Double', {}, { ...streams, call: 'd:10' });
  await read('accepted', 'd:10', { inputCredit: { x: 1 } });
  send('item', 'd:10', { slot: 'x', seq: 0, data: 3 });
  await read('item', 'd:10', { slot: '$out', seq: 0, data: 6 });
  await read('credit', 'd:10', { slot: 'x', credit: 1 });
  send('item', 'd:10', { slot: 'x', seq: 1, data: 4 });
  send('complete', 'd:10', { slot: 'x', count: 2 });
  request('parallel', 'IQuotes.TotalAsync', [6, 7]);
  await result('parallel', 42);
  wire.send({ jsonrpc, method: '$/cancelRequest', params: { id: 22 } });
  cancelled(await wire.receive(), 22);
  send('credit', 'd:10', { slot: '$out', credit: 1 });
  await drain('d:10');

  for (const [id, call] of [['paired', 'd:11'], ['stop', 'd:12'], ['cancel', 'd:13'], ['race', 'd:14']]) {
    request(id, 'IMath.Subtract', {}, { version: 1, call, inputs: ['y', 'x'], outputCredit: 1 });
    await read('accepted', call, { inputCredit: { x: 1, y: 1 } });
    send('item', call, { slot: 'y', seq: 0, data: 4 });
    send('item', call, { slot: 'x', seq: 0, data: 10 });
    await read('item', call, { slot: '$out', seq: 0, data: 6 });

    // Both inputs advance while the consumer holds the only output credit.
    await read('credit', call, { slot: 'x', credit: 1 });
    send('item', call, { slot: 'x', seq: 1, data: 2 });
    await read('credit', call, { slot: 'y', credit: 1 });
    send('item', call, { slot: 'y', seq: 1, data: 7 });
    if (id !== 'stop') send('complete', call, { slot: 'y', count: 2 });
    request('quote', 'IQuotes.TotalAsync', [6, 7]);
    await result('quote', 42);
    send('credit', call, { slot: '$out', credit: 1 });
    await read('item', call, { slot: '$out', seq: 1, data: -5 });
    await read('credit', call, { slot: 'x', credit: 1 });

    if (id === 'cancel') {
      send('cancel', call);
      cancelled(await wire.receive(), id);
      send('complete', call, { slot: 'x', count: 2 });
      await drain(call);
      continue;
    }
    send('complete', call, { slot: 'x', count: 2 });
    if (id === 'stop') await read('stop', call, { slot: 'y' });
    // A cancellation immediately after the last half-close may lose to success.
    if (id === 'race') send('cancel', call);
    const terminal = await wire.receive();
    if (id === 'race' && 'error' in terminal) {
      cancelled(terminal, id);
      await drain(call);
      continue;
    }
    assert.deepEqual(terminal, {
      jsonrpc, method: '$/stream/complete', params: { call, slot: '$out', count: 2 },
    });
    await result(id, { call, count: 2 });
  }

  // No trailing terminal response can be mistaken for a later call.
  request(20, 'IQuotes.TotalAsync', [6, 7]);
  await result(20, 42);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  for (const mode of ['--stdio', '--stdio-content-length']) {
    await withGateway([mode, ...process.argv.slice(2)], replayDouble);
    console.log('Node', mode, 'replayDouble streams/1 passed');
    await withGateway([mode, ...process.argv.slice(2)], exercise);
    console.log('Node', mode, 'streams/1 passed');
  }
}
