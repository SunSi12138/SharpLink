import assert from 'node:assert/strict';
import { randomInt } from 'node:crypto';
import { call, checkCancellation, checkHttp, checkStreamAndCallback, request } from './quotes.mjs';
import { supportsInt64 } from './json.mjs';
import { checkReceipts, checkReview } from './receipts.mjs';
import { httpCall, RpcClient } from './rpc.mjs';
import { exercise as exerciseDuplex } from './streams.mjs';
import { post, websocket } from './wire.mjs';

const marker = randomInt(1, 1_000_000_000);
await checkHttp(marker);
await checkReceipts((method, params) => httpCall(post, method, params));
const schemaCall = httpCall(post, 'sharplink.schema.get', ['IQuotes']);
if (supportsInt64) {
  const schema = await schemaCall;
  const ids = [schema.contractId, ...schema.methods.flatMap(m => [m.methodId, m.signatureHash])];
  assert(ids.every(id => typeof id === 'bigint' || Number.isSafeInteger(id)));
  assert(ids.some(id => typeof id === 'bigint'));
  console.log('Node HTTP passed (Int64, UInt64, schema IDs and signature hashes)');
} else {
  await assert.rejects(schemaCall, /context.source and JSON.rawJSON/);
  console.log('Node HTTP rejected schema with unsafe integers on this runtime');
}
console.log('Node HTTP passed (auth, total, notification, batch, schema, errors)');

const ws = await websocket();
try {
  assert.equal(await call(ws, 'IQuotes.TotalAsync', [3, 250], 6), 750);
  let receiptId = supportsInt64 ? 9007199254740993n : 23;
  await checkReceipts((method, params) => call(ws, method, params, receiptId++));
  ws.send(request('IQuotes.MarkAsync', { marker: marker + 1 }));
  assert.equal(await call(ws, 'IQuotes.WaitForMarkAsync', [marker + 1], 7), marker + 1);
  const peer = new RpcClient(ws);
  await checkStreamAndCallback(peer, subtotal => Math.floor(subtotal / 2));
  await checkCancellation(peer);
  await checkReview(peer);

  // Mutate the second input while the first result is visible to the consumer.
  const x = [3, 4];
  const items = peer.stream('IMath.Double', {}, { x });
  assert.deepEqual(await items.next(), { value: 6, done: false });
  x[1] = 'x'.repeat(peer.limits.maxItemBytes);
  await assert.rejects(items.next(), /negotiated size/);
  assert.equal(peer.pending.size, 0);
  assert.equal(peer.streams.size, 0);
  assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
  await ws.close();
} finally {
  ws.socket.destroy();
}

const duplex = await websocket();
try {
  await exerciseDuplex(duplex);
  await duplex.close();
} finally {
  duplex.socket.destroy();
}

console.log('Node WebSocket passed (DTO callback and stream, notification, credit, admission, cancellation, duplex)');
