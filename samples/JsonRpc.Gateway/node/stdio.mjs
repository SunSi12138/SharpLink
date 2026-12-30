import assert from 'node:assert/strict';
import { checkReceipts, checkReview } from './receipts.mjs';
import { RpcClient } from './rpc.mjs';
import { withGateway } from './stdio-wire.mjs';

await withGateway(process.argv.slice(2), async wire => {
  const peer = new RpcClient(wire);
  await checkReceipts((method, params) => peer.call(method, params));
  await checkReview(peer);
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
