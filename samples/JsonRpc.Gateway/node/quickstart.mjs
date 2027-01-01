import assert from 'node:assert/strict';
import { randomInt } from 'node:crypto';
import { RpcClient, httpCall } from './rpc.mjs';
import { post, websocket } from './wire.mjs';

const total = await httpCall(post, 'IQuotes.TotalAsync', { units: 3, cents: 250 });
assert.equal(total, 750);
const ws = await websocket();
try {
  const peer = new RpcClient(ws);
  const marker = randomInt(1, 1_000_000_000);
  peer.notify('IQuotes.MarkAsync', [marker]);
  assert.equal(await peer.call('IQuotes.WaitForMarkAsync', [marker]), marker);
  peer.on('Client.Discount', ({ subtotal }) => peer.call('IQuotes.TotalAsync', [1, Math.floor(subtotal / 2)]));
  const prices = [];
  for await (const price of peer.stream('IQuotes.WatchAsync', [110, 3])) {
    prices.push(price);
  }
  assert.deepEqual(prices, [110, 111, 112]);
  const doubled = [];
  for await (const item of peer.stream('IMath.Double', {}, { x: [3, 5, 8] })) doubled.push(item);
  assert.deepEqual(doubled, [6, 10, 16]);
  assert.equal(await peer.upload('IMath.Sum', {}, { y: [22], x: [12, 8] }), 42);
  const differences = [];
  for await (const item of peer.stream('IMath.Subtract', {}, { y: [4, 7], x: [10, 2] })) differences.push(item);
  assert.deepEqual(differences, [6, -5]);
  assert.equal(peer.pending.size, 0);
  assert.equal(peer.streams.size, 0);
  const discounted = await peer.call('IQuotes.DiscountAsync', [total]);
  assert.equal(discounted, 375);
  const waiting = peer.start('IQuotes.WaitAsync', []);
  peer.on('Client.Ready', () => null, waiting.cancel);
  await assert.rejects(waiting.result(), error => error.code === -32001 && error.data.code === 'Cancelled');
  console.log('Node quotes', prices, 'discounted total', discounted);
  await ws.close();
} finally {
  ws.socket.destroy();
}
