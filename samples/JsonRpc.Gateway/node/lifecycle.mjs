// Cross-process acceptance for live prices, expiring identities and bounded streams.
import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { stringifyJson } from './json.mjs';
import { RpcClient, RpcError } from './rpc.mjs';
import { withGateway } from './stdio-wire.mjs';

const jsonrpc = '2.0';
const request = (id, method, params = {}) => ({ jsonrpc, id, method, params });
const control = (event, call, fields) => ({ jsonrpc, method: '$/stream/' + event, params: { call, ...fields } });
const result = (id, value) => ({ jsonrpc, id, result: value });

function failed(reply, id, code, reason) {
  assert.equal(reply.jsonrpc, jsonrpc);
  assert.equal(reply.id, id);
  assert(!('result' in reply));
  assert.equal(reply.error.code, code);
  assert.equal(reply.error.data.code, reason);
}

async function negotiate(wire) {
  const limits = { extensions: ['streams/1'], maxActiveStreams: 3, maxItemBytes: 1024, window: 1 };
  wire.send(request(1, 'sharplink.capabilities', limits));
  assert.deepEqual(await wire.receive(), result(1, limits));
}

function opening(id, method = 'IMath.Double', inputs = ['x'], output = true) {
  const streams = { version: 1, call: 'd:' + id, inputs };
  if (output) streams.outputCredit = 1;
  return { ...request(id, method), _meta: { streams } };
}

async function rollover(wire) {
  await negotiate(wire);
  const book = 'JsonRpc.Gateway.IPriceBook';
  const quotes = 'JsonRpc.Gateway.IQuotes';

  async function catalog() {
    wire.send(request('catalog', 'sharplink.schema.list'));
    const reply = await wire.receive();
    assert.deepEqual(reply, result('catalog', reply.result));
    return reply.result.sort();
  }

  async function start(id) {
    wire.send(opening(id, book + '.Totals', ['units']));
    assert.deepEqual(await wire.receive(), control('accepted', 'd:' + id, { inputCredit: { units: 1 } }));
  }

  async function quote(id, seq, units, expected) {
    const call = 'd:' + id;
    wire.send(control('item', call, { slot: 'units', seq, data: units }));
    // TCP can consume the input before or after forwarding its result.
    const frames = [await wire.receive(), await wire.receive()];
    assert.deepEqual(new Set(frames), new Set([
      control('credit', call, { slot: 'units', credit: 1 }),
      control('item', call, { slot: '$out', seq, data: expected }),
    ]));
    wire.send(control('credit', call, { slot: '$out', credit: 1 }));
  }

  async function finish(id, count) {
    const call = 'd:' + id;
    wire.send(control('complete', call, { slot: 'units', count }));
    assert.deepEqual(await wire.receive(), control('complete', call, { slot: '$out', count }));
    assert.deepEqual(await wire.receive(), result(id, { call, count }));
  }

  assert.deepEqual(await catalog(), [book, quotes]);
  await start(2);
  await quote(2, 0, 3, 6);
  wire.send(request('change', book + '.PublishAsync'));
  assert.deepEqual(await wire.receive(), result('change', null));
  const deadline = performance.now() + 5000;
  while (true) {
    const names = await catalog();
    if (names.length === 1 && names[0] === book) break;
    assert(performance.now() < deadline, 'New catalog did not arrive');
    await delay(10);
  }
  wire.send(request('old', quotes + '.TotalAsync', [6, 7]));
  failed(await wire.receive(), 'old', -32601, 'Unimplemented');
  await start(3);
  await quote(3, 0, 4, 12);
  await quote(2, 1, 4, 8);
  await finish(3, 1);
  await finish(2, 2);
}

async function expiry(wire) {
  await negotiate(wire);
  wire.send(opening(2));
  assert.deepEqual(await wire.receive(), control('accepted', 'd:2', { inputCredit: { x: 1 } }));
  wire.send(control('item', 'd:2', { slot: 'x', seq: 0, data: 3 }));
  assert.deepEqual(await wire.receive(), control('item', 'd:2', { slot: '$out', seq: 0, data: 6 }));
  assert.deepEqual(await wire.receive(), control('credit', 'd:2', { slot: 'x', credit: 1 }));
  failed(await wire.receive(), 2, -32006, 'AuthenticationExpired');
  wire.send(request(3, 'IQuotes.TotalAsync', [6, 7]));
  failed(await wire.receive(), 3, -32006, 'AuthenticationExpired');
}

async function waitForMark(wire, marker) {
  wire.send(request('mark', 'IQuotes.WaitForMarkAsync', [marker]));
  assert.deepEqual(await wire.receive(), result('mark', marker));
}

async function join(wire, id, { cancel }) {
  const call = 'd:' + id;
  wire.send(opening(id, 'IMath.JoinAsync', ['right', 'left']));
  assert.deepEqual(await wire.receive(), control('accepted', call, { inputCredit: { left: 1, right: 1 } }));
  for (const [seq, data] of [3, 4].entries()) {
    wire.send(control('item', call, { slot: 'left', seq, data }));
    assert.deepEqual(await wire.receive(), control('credit', call, { slot: 'left', credit: 1 }));
  }
  wire.send(control('complete', call, { slot: 'left', count: 2 }));
  assert.deepEqual(await wire.receive(), control('item', call, { slot: '$out', seq: 0, data: 7 }));

  // Wait for the right reader itself, then quote before returning output credit.
  for (const [seq, data] of [8, 9].entries()) {
    wire.send(control('item', call, { slot: 'right', seq, data }));
    if (seq === 1) wire.send(control('complete', call, { slot: 'right', count: 2 }));
    await waitForMark(wire, data);
    wire.send(request('parallel', 'IQuotes.TotalAsync', [6, 7]));
    assert.deepEqual(await wire.receive(), result('parallel', 42));
    if (seq === 1 && cancel) {
      wire.send(control('cancel', call));
      failed(await wire.receive(), id, -32001, 'Cancelled');
      wire.send(control('credit', call, { slot: '$out', credit: 1 }));
      return;
    }
    wire.send(control('credit', call, { slot: '$out', credit: 1 }));
    assert.deepEqual(await wire.receive(), control('item', call, { slot: '$out', seq: seq + 1, data: -data }));
    if (seq === 0) assert.deepEqual(await wire.receive(), control('credit', call, { slot: 'right', credit: 1 }));
  }
  assert.deepEqual(await wire.receive(), control('complete', call, { slot: '$out', count: 3 }));
  assert.deepEqual(await wire.receive(), result(id, { call, count: 3 }));
}

async function bounded(wire) {
  await negotiate(wire);

  async function upload(id) {
    const call = 'd:' + id;
    wire.send(opening(id, 'IMath.Sum', ['x', 'y'], false));
    assert.deepEqual(await wire.receive(), control('accepted', call, { inputCredit: { x: 1, y: 1 } }));
    // Sum consumes x before y. This leaves exactly one Int32 buffered.
    wire.send(control('item', call, { slot: 'y', seq: 0, data: 42 }));
  }

  await upload(2);
  wire.send(opening(3, 'IMath.Sum', ['x', 'y'], false));
  assert.deepEqual(await wire.receive(), control('accepted', 'd:3', { inputCredit: { x: 1, y: 1 } }));
  // Both admission permits are held. The queued stream cannot reach accepted.
  wire.send(opening(4));
  wire.send(control('cancel', 'd:4'));
  failed(await wire.receive(), 4, -32001, 'Cancelled');
  wire.send(control('item', 'd:3', { slot: 'y', seq: 0, data: 7 }));
  failed(await wire.receive(), 3, -32004, 'ResourceExhausted');
  wire.send(control('cancel', 'd:2'));
  failed(await wire.receive(), 2, -32001, 'Cancelled');
  await upload(5);
  wire.send(control('complete', 'd:5', { slot: 'y', count: 1 }));
  wire.send(control('complete', 'd:5', { slot: 'x', count: 0 }));
  assert.deepEqual(await wire.receive(), result(5, 42));

  for (const [id, count] of [[6, 1], [7, 2]]) {
    const call = 'd:' + id;
    wire.send(opening(id));
    assert.deepEqual(await wire.receive(), control('accepted', call, { inputCredit: { x: 1 } }));
    for (let seq = 0; seq < count; seq++) {
      if (seq) wire.send(control('credit', call, { slot: '$out', credit: 1 }));
      wire.send(control('item', call, { slot: 'x', seq, data: 3 + seq }));
      assert.deepEqual(await wire.receive(), control('item', call, { slot: '$out', seq, data: 6 + seq * 2 }));
      assert.deepEqual(await wire.receive(), control('credit', call, { slot: 'x', credit: 1 }));
    }
    wire.send(control('cancel', call));
    failed(await wire.receive(), id, -32001, 'Cancelled');
    wire.send(control('complete', call, { slot: 'x', count }));
  }

  async function reverse(call, phase) {
    wire.send(request(phase, 'IMath.ReversePair'));
    const callback = await wire.receive();
    assert.equal(callback.method, 'PeerMath.Double');
    assert.match(callback.id, /^s:/);
    assert.deepEqual(callback._meta.streams, { version: 1, call, inputs: ['x'], outputCredit: 1 });
    if (phase !== 'opening') {
      wire.send(control('accepted', call, { inputCredit: { x: 1 } }));
      assert.deepEqual(await wire.receive(), control('item', call, { slot: 'x', seq: 0, data: 3 }));
    }
    return callback.id;
  }

  async function reverseFailure(id, phase, code, reason) {
    const replies = [await wire.receive(), await wire.receive()];
    const cancel = replies.find(m => 'method' in m);
    assert.deepEqual(cancel, { jsonrpc, method: '$/cancelRequest', params: { id } });
    failed(replies.find(m => m !== cancel), phase, code, reason);
    wire.send({ jsonrpc, id, error: { code: -32001, message: 'Cancelled' } });
  }

  let ordinal = 0;
  for (const phase of ['opening', 'blocked', 'first', 'last']) {
    const call = 'l:' + (++ordinal);
    const callbackId = await reverse(call, phase);
    if (phase === 'first' || phase === 'last') {
      wire.send(control('item', call, { slot: '$out', seq: 0, data: 6 }));
      assert.deepEqual(await wire.receive(), control('credit', call, { slot: '$out', credit: 1 }));
    }
    if (phase === 'last') {
      wire.send(control('credit', call, { slot: 'x', credit: 1 }));
      assert.deepEqual(await wire.receive(), control('item', call, { slot: 'x', seq: 1, data: 4 }));
      assert.deepEqual(await wire.receive(), control('complete', call, { slot: 'x', count: 2 }));
      wire.send(control('item', call, { slot: '$out', seq: 1, data: 8 }));
      assert.deepEqual(await wire.receive(), control('credit', call, { slot: '$out', credit: 1 }));
    }
    wire.send(request('parallel', 'IQuotes.TotalAsync', [6, 7]));
    assert.deepEqual(await wire.receive(), result('parallel', 42));
    wire.send({ jsonrpc, method: '$/cancelRequest', params: { id: phase } });
    await reverseFailure(callbackId, phase, -32001, 'Cancelled');
  }

  await join(wire, 8, { cancel: true });
  await waitForMark(wire, -1);
  await join(wire, 9, { cancel: false });
  await waitForMark(wire, -2);
  wire.send(opening(10, 'IMath.JoinAsync', ['right', 'left']));
  assert.deepEqual(await wire.receive(), control('accepted', 'd:10', { inputCredit: { left: 1, right: 1 } }));
  for (const slot of ['right', 'left']) wire.send(control('complete', 'd:10', { slot, count: 0 }));
  assert.deepEqual(await wire.receive(), control('complete', 'd:10', { slot: '$out', count: 0 }));
  assert.deepEqual(await wire.receive(), result(10, { call: 'd:10', count: 0 }));
  await waitForMark(wire, -3);

  // An upload and a reverse output on the same connection share the byte limit.
  await upload(11);
  const callbackId = await reverse('l:5', 'shared');
  wire.send(control('item', 'l:5', { slot: '$out', seq: 0, data: 6 }));
  await reverseFailure(callbackId, 'shared', -32004, 'ResourceExhausted');
  await reverse('l:6', 'eof');
  wire.writer.end();
  const replies = [await wire.receive(), await wire.receive()];
  failed(replies.find(m => m.id === 11), 11, -32001, 'Cancelled');
  failed(replies.find(m => m.id === 'eof'), 'eof', -32003, 'Unavailable');
}

async function slowReaders(wire) {
  // Keep both queues observable after the iterators release their registrations.
  // Measure UTF-8 JSON payloads, excluding framing, runtime overhead and RSS.
  const queues = [];

  function buffered() {
    let items = 0, bytes = 0;
    for (const queue of queues) {
      items += queue.length;
      for (const item of queue) bytes += Buffer.byteLength(stringifyJson(item));
    }
    return [items, bytes];
  }

  async function consume(start) {
    const prices = peer.stream('IQuotes.WatchAsync', [start, 2]);
    const first = await prices.next();
    assert(!first.done && first.value === start, 'Lost buffered output');
    await assert.rejects(prices.next(), error =>
      error instanceof RpcError && error.code === -32001 && error.data.code === 'Cancelled');
  }

  class SlowReader extends RpcClient {
    async read() {
      await super.read();
      if (!this.streams.size) return; // Negotiation
      const stream = [...this.streams.values()].at(-1);
      if (!stream.queue.length) return; // Acceptance
      assert.deepEqual([stream.accepted, stream.received, stream.credit], [true, 1, false]);
      queues.push(stream.queue);
      if (queues.length === 1) {
        // Let a nested reader run before the outer iterator can dequeue.
        assert.deepEqual(buffered(), [1, 3]);
        await consume(1_000_000);
        assert.deepEqual(buffered(), [1, 3]);
        return;
      }

      assert.deepEqual([this.limits.maxActiveStreams, this.limits.window], [2, 1]);
      assert.deepEqual(queues.map(queue => queue.length), [1, 1]);
      this.peak = [this.streams.size, this.pending.size, ...buffered()];
      assert.deepEqual(this.peak, [2, 2, 2, 10]);
      await assert.rejects(this.stream('IQuotes.WatchAsync', [1, 2]).next(), /Too many active streams/);

      // EOF with both output credits exhausted. Route one terminal per ID
      // in either order before resuming either consumer.
      wire.writer.end();
      for (const remaining of [1, 0]) {
        await super.read();
        assert.equal(this.pending.size, remaining);
        assert.deepEqual(buffered(), this.peak.slice(2));
      }
    }
  }

  const peer = new SlowReader(wire);
  await consume(100);
  const final = [peer.streams.size, peer.pending.size, ...buffered()];
  assert.deepEqual(final, [0, 0, 0, 0]);
  console.log('Node', wire.framed ? 'Content-Length' : 'NDJSON',
    '(streams, pending, queuedItems, queuedJsonBytes) peak', peer.peak, 'final', final);
}

for (const [mode, scenario] of [
  ['--stdio', rollover], ['--stdio', expiry], ['--stdio', bounded], ['--stdio-content-length', bounded],
]) {
  await withGateway([mode, ...process.argv.slice(2), '--' + scenario.name], scenario);
  console.log('Node', mode, scenario.name, 'streams/1 passed');
}

for (const mode of ['--stdio', '--stdio-content-length']) {
  await withGateway([mode, ...process.argv.slice(2), '--bounded'], slowReaders);
  console.log('Node', mode, 'slowReaders streams/1 passed');
}
