import assert from 'node:assert/strict';
import { post } from './wire.mjs';

export function request(method, params, id) {
  return id === undefined ? { jsonrpc: '2.0', method, params } : { jsonrpc: '2.0', method, params, id };
}

function result(reply, id) {
  assert.equal(reply.jsonrpc, '2.0');
  assert.equal(reply.id, id);
  assert('result' in reply, reply.error?.message ?? 'Expected a successful JSON-RPC response');
  return reply.result;
}

function error(reply, id, number, name) {
  assert.equal(reply.id, id);
  assert.equal(reply.error.code, number);
  assert.equal(reply.error.data.code, name);
  return reply.error.data.detailCode;
}

export async function checkHttp(marker) {
  const total = request('IQuotes.TotalAsync', { cents: 250, units: 3 }, 1);
  error(await post(total, 401, false), null, -32005, 'AuthenticationRejected');
  assert.equal(result(await post(total), 1), 750);
  const mark = request('IQuotes.MarkAsync', [marker]);
  assert.equal(await post(mark, 204), null);
  const batch = await post([request('IQuotes.WaitForMarkAsync', [marker], 2), mark,
    request('sharplink.schema.list', {}, 3)]);
  assert.equal(batch.length, 2);
  const byId = new Map(batch.map(reply => [reply.id, reply]));
  assert.equal(result(byId.get(2), 2), marker);
  assert(result(byId.get(3), 3).includes('IQuotes'));
  error(await post(request('IQuotes.TotalAsync', [-1, 0], 4)), 4, -32602, 'InvalidArgument');
  error(await post(request('IQuotes.Missing', [], 5)), 5, -32601, 'Unimplemented');
}

export async function call(ws, method, params, id) {
  ws.send(request(method, params, id));
  return result(await ws.receive(), id);
}

async function callback(ws, method) {
  const message = await ws.receive();
  assert.equal(message.method, method);
  assert(message.id.startsWith('s:'));
  return message;
}

function answer(ws, { id }, value) {
  ws.send({ jsonrpc: '2.0', id, result: value });
}

async function watch(peer, params, id) {
  const streams = await peer.streamDescriptor();
  const ws = peer.transport;
  ws.send({ ...request('IQuotes.WatchAsync', params, id), _meta: { streams } });
  assert.deepEqual(await ws.receive(), request('$/stream/accepted', { call: streams.call, inputCredit: {} }));
  return streams.call;
}

export async function checkStreamAndCallback(peer, discount) {
  const ws = peer.transport;
  const stream = await watch(peer, { start: 110, count: 3 }, 10);
  for (let seq = 0; seq < 3; seq++) {
    assert.deepEqual(await ws.receive(), request('$/stream/item', { call: stream, slot: '$out', seq, data: 110 + seq }));
    if (seq === 0) {
      // The stream is waiting for credit. Hold the second admission slot with a callback.
      ws.send(request('IQuotes.DiscountAsync', [750], 11));
      const reverse = await callback(ws, 'Client.Discount');
      const busy = await post(request('IQuotes.TotalAsync', [1, 1], 12));
      assert.equal(error(busy, 12, -32004, 'ResourceExhausted'), 3);
      answer(ws, reverse, discount(reverse.params.subtotal));
      assert.equal(result(await ws.receive(), 11), 375);
    }
    if (seq < 2) ws.send(request('$/stream/credit', { call: stream, slot: '$out', credit: 1 }));
  }
  assert.deepEqual(await ws.receive(), request('$/stream/complete', { call: stream, slot: '$out', count: 3 }));
  assert.deepEqual(result(await ws.receive(), 10), { call: stream, count: 3 });
}

export async function checkCancellation(peer) {
  const ws = peer.transport;
  const stream = await watch(peer, [200, 10], 20);
  assert.deepEqual(await ws.receive(), request('$/stream/item', { call: stream, slot: '$out', seq: 0, data: 200 }));
  ws.send(request('$/stream/cancel', { call: stream }));
  error(await ws.receive(), 20, -32001, 'Cancelled');

  ws.send(request('IQuotes.WaitAsync', [], 21));
  answer(ws, await callback(ws, 'Client.Ready'), true);
  ws.send(request('$/cancelRequest', { id: 21 }));
  error(await ws.receive(), 21, -32001, 'Cancelled');
  assert.equal(await call(ws, 'IQuotes.TotalAsync', [6, 7], 22), 42);
}
