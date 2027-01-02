import assert from 'node:assert/strict';
import { checkReceipts, checkReview } from './receipts.mjs';
import { RpcClient } from './rpc.mjs';
import { withGateway } from './stdio-wire.mjs';

async function checkInterleavedDuplex(peer) {
  function checkActive(count) {
    assert.equal(peer.streams.size, count);
    assert.equal(peer.pending.size, count);
  }

  const method = 'IMath.Subtract';
  const first = peer.stream(method, {}, { x: [12, 23], y: [2, 3] });
  const second = peer.stream(method, {}, { y: [3, 2, 1], x: [10, 8, 6] });
  assert.deepEqual(await first.next(), { done: false, value: 10 });
  assert.deepEqual(await second.next(), { done: false, value: 7 });
  checkActive(2);
  assert.deepEqual(await first.next(), { done: false, value: 20 });
  assert.equal((await first.next()).done, true);
  checkActive(1);
  // Reuse the completed call's slot while the second consumer withholds credit.
  const third = peer.stream(method, {}, { x: [5, 8, 11], y: [8, 12, 16] });
  assert.deepEqual(await third.next(), { done: false, value: -3 });
  checkActive(2);
  await second.return(); // Wait for cancellation before checking the surviving stream.
  checkActive(1);
  assert.deepEqual(await third.next(), { done: false, value: -4 });
  assert.deepEqual(await third.next(), { done: false, value: -5 });
  assert.equal((await third.next()).done, true);
  checkActive(0);
}

await withGateway(process.argv.slice(2), async wire => {
  const peer = new RpcClient(wire);
  await checkReceipts((method, params) => peer.call(method, params));
  await checkReview(peer);
  await checkInterleavedDuplex(peer);
  peer.notify('IQuotes.MarkAsync', [123]);
  assert.equal(await peer.call('IQuotes.WaitForMarkAsync', [123]), 123);
  peer.on('Client.Discount', ({ subtotal }) => peer.call('IQuotes.TotalAsync', [1, Math.floor(subtotal / 2)]));
  assert.equal(await peer.call('IQuotes.DiscountAsync', [750]), 375);

  const prices = [];
  for await (const price of peer.stream('IQuotes.WatchAsync', [110, 5])) {
    prices.push(price);
    if (prices.length === 2) {
      assert.equal(await peer.call('IQuotes.TotalAsync', [6, 7]), 42);
      break;
    }
  }
  assert.deepEqual(prices, [110, 111]);
  const waiting = peer.start('IQuotes.WaitAsync', []);
  peer.on('Client.Ready', () => null, waiting.cancel);
  await assert.rejects(waiting.result(), error => error.code === -32001 && error.data.code === 'Cancelled');
});
console.log('Node', process.argv[2], 'passed (DTO callback and stream, nested callback, credit, cancellation)');
