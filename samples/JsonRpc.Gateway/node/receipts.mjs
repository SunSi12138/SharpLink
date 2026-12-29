import assert from 'node:assert/strict';
import { supportsInt64 } from './json.mjs';

export async function checkReceipts(invoke) {
  async function check(orderId, quoteId) {
    const receipt = await invoke('IQuotes.ReceiptAsync', { orderId, quoteId });
    assert.deepEqual(receipt, { OrderId: orderId, QuoteId: quoteId });
  }

  await check(Number.MIN_SAFE_INTEGER, Number.MAX_SAFE_INTEGER);
  if (supportsInt64) {
    await check(-9223372036854775808n, 18446744073709551615n);
    await check(9223372036854775807n, 9007199254740993n);
  }
}
