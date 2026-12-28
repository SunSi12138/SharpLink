import assert from 'node:assert/strict';
import { randomInt } from 'node:crypto';
import { call, checkCancellation, checkHttp, checkStreamAndCallback, request } from './quotes.mjs';
import { websocket } from './wire.mjs';

const marker = randomInt(1, 1_000_000_000);
await checkHttp(marker);
console.log('Node HTTP passed (auth, total, notification, batch, schema, errors)');

const ws = await websocket();
try {
  assert.equal(await call(ws, 'IQuotes.TotalAsync', [3, 250], 6), 750);
  ws.send(request('IQuotes.MarkAsync', { marker: marker + 1 }));
  assert.equal(await call(ws, 'IQuotes.WaitForMarkAsync', [marker + 1], 7), marker + 1);
  await checkStreamAndCallback(ws, subtotal => Math.floor(subtotal / 2));
  await checkCancellation(ws);
  await ws.close();
} finally {
  ws.socket.destroy();
}

console.log('Node WebSocket passed (unary, notification, credit, admission, callback, cancellation)');
