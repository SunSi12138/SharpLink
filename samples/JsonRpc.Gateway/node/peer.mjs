import assert from 'node:assert/strict';
import { RpcClient } from './rpc.mjs';
import { websocket } from './wire.mjs';

const ws = await websocket('/rpc/peer');
try {
  const peer = new RpcClient(ws);
  const accepted = [];
  peer.on('Client.Discount', ({ subtotal }) => Math.floor(subtotal / 2));
  peer.on('Client.Accepted', ({ cents }) => accepted.push(cents));
  await peer.read();
  await peer.read();
  assert.deepEqual(accepted, [375]);
  console.log('Node confirmed discount', accepted[0]);
  await ws.close();
} finally {
  ws.socket.destroy();
}
