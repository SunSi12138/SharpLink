import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
import { withGateway } from './stdio-wire.mjs';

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

  wire.send([]);
  assert.equal((await wire.receive()).error.code, -32600);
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
  request(16, 'sharplink.capabilities', limits);
  await result(16, limits);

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

  function cancelled(reply, id) {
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

  // The first output exhausted its credit. Leave a second input waiting for output.
  request(22, 'IMath.Double', {}, { ...streams, call: 'd:10' });
  await read('accepted', 'd:10', { inputCredit: { x: 1 } });
  send('item', 'd:10', { slot: 'x', seq: 0, data: 3 });
  await read('item', 'd:10', { slot: '$out', seq: 0, data: 6 });
  await read('credit', 'd:10', { slot: 'x', credit: 1 });
  send('item', 'd:10', { slot: 'x', seq: 1, data: 4 });
  send('complete', 'd:10', { slot: 'x', count: 2 });
  wire.send({ jsonrpc, method: '$/cancelRequest', params: { id: 22 } });
  cancelled(await wire.receive(), 22);
  send('credit', 'd:10', { slot: '$out', credit: 1 });

  // No trailing terminal response can be mistaken for a later call.
  request(20, 'IQuotes.TotalAsync', [6, 7]);
  await result(20, 42);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  for (const mode of ['--stdio', '--stdio-content-length']) {
    await withGateway([mode, ...process.argv.slice(2)], exercise);
    console.log('Node', mode, 'streams/1 passed');
  }
}
