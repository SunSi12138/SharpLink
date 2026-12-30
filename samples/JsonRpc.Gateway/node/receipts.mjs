import assert from 'node:assert/strict';
import { supportsInt64 } from './json.mjs';

const original = supportsInt64
  ? { OrderId: -9223372036854775808n, QuoteId: 18446744073709551615n }
  : { OrderId: Number.MIN_SAFE_INTEGER, QuoteId: Number.MAX_SAFE_INTEGER };
const revision = supportsInt64
  ? { OrderId: 9223372036854775807n, QuoteId: 9007199254740993n }
  : { OrderId: 2, QuoteId: 43 };

export async function checkReceipts(invoke) {
  const method = 'IQuotes.ReceiptAsync';
  const named = await invoke(method, { quoteId: original.QuoteId, orderId: original.OrderId });
  assert.deepEqual(named, original);
  assert.deepEqual(await invoke(method, [revision.OrderId, revision.QuoteId]), revision);
  if (supportsInt64) {
    const safe = { OrderId: Number.MIN_SAFE_INTEGER, QuoteId: Number.MAX_SAFE_INTEGER };
    assert.deepEqual(await invoke(method, [safe.OrderId, safe.QuoteId]), safe);
  }
}

export async function checkReview(peer) {
  const method = 'IQuotes.ReviewAsync';
  await assert.rejects(peer.stream(method, [null]).next(), error => error.code === -32602);
  peer.on('Client.Revise', ({ receipt }) => {
    assert.deepEqual(receipt, original);
    return revision;
  });
  const items = [];
  for await (const item of peer.stream(method, { receipt: original })) items.push(item);
  assert.deepEqual(items, [original, revision]);

  // A rejected callback must close the stream after the first committed item.
  async function rejected(value, code) {
    peer.on('Client.Revise', () => value);
    const stream = peer.stream(method, [original]);
    assert.deepEqual(await stream.next(), { done: false, value: original });
    await assert.rejects(stream.next(), error => error.code === -32603 && error.data.code === code);
  }
  await rejected(null, 'DataLoss');
  await rejected({ ...revision, QuoteId: 1e16 }, 'Internal');
}
