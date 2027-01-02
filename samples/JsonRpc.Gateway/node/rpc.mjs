import { JsonEncodingError, streamItemBytes, stringifyJson } from './json.mjs';

// Inject a JSON transport with send(message) and async receive().
export class RpcError extends Error {
  constructor(error) {
    super(error.message);
    this.code = error.code;
    this.data = error.data;
  }
}

function request(method, params, id) {
  const message = { jsonrpc: '2.0', method, params };
  if (id !== undefined) message.id = id;
  return message;
}

function result(reply, id) {
  if (reply.jsonrpc !== '2.0' || reply.id !== id || ('result' in reply) === ('error' in reply)) {
    throw new Error('Unexpected JSON-RPC response');
  }
  if ('error' in reply) throw new RpcError(reply.error);
  return reply.result;
}

export async function httpCall(post, method, params) {
  return result(await post(request(method, params, 1)), 1);
}

// Each input is a finite array. Negotiate a one-item window per slot.
class Stream {
  constructor(client, id, descriptor, inputs) {
    this.client = client;
    this.id = id;
    this.call = descriptor.call;
    this.inputs = inputs;
    this.slots = descriptor.inputs;
    this.positions = new Map(this.slots.map(slot => [slot, 0]));
    this.accepted = false;
    this.output = 'outputCredit' in descriptor;
    this.credit = this.output;
    this.queue = [];
    this.received = 0;
    this.closed = false;
    this.cancelling = false;
    // Reject bad finite inputs before sending the opening request.
    for (const slot of this.slots) {
      for (const item of this.input(slot, 0)) this.checkUpload(item);
    }
  }

  input(slot, sent) {
    const values = this.inputs[slot];
    if (!Array.isArray(values)) throw new TypeError('Expected a finite input array');
    if (values.length < sent) throw new RangeError('Stream input shorter than its sent prefix');
    return values;
  }

  cancel() {
    if (!this.reply && !this.cancelling) {
      this.cancelling = true;
      this.send('cancel');
    }
  }

  send(event, fields) {
    this.client.notify('$/stream/' + event, { call: this.call, ...fields });
  }

  checkUpload(item) {
    this.checkSize(Buffer.byteLength(stringifyJson(item)));
  }

  checkSize(size) {
    if (size > this.client.limits.maxItemBytes) {
      throw new Error('Stream item exceeds negotiated size');
    }
  }

  *produce(slot) {
    // A final credit can cross a half-close. Never restart a stopped input.
    if (this.cancelling || !this.positions.has(slot)) return;
    let seq = this.positions.get(slot);
    const values = this.input(slot, seq);
    if (seq < values.length) {
      const data = values[seq];
      this.checkUpload(data); // The caller may have mutated a later item while waiting for credit.
      yield ['item', { slot, seq, data }];
      this.positions.set(slot, ++seq);
    }
    // A synchronous send callback can also change the array or replace the slot.
    if (seq === this.input(slot, seq).length) {
      yield ['complete', { slot, count: seq }];
      this.positions.delete(slot);
    }
  }

  *responses(method, params) {
    try {
      yield* this.frame(method, params);
    } catch (error) {
      // A nested unary can own the reader. Drain this stream's terminal before
      // raising its local validation error in the stream's waiter.
      this.failure = error;
      this.cancel();
    }
  }

  *frame(method, params) {
    if (method === '$/stream/accepted') {
      const { inputCredit } = params;
      const slots = this.slots;
      if (this.accepted || !inputCredit || Array.isArray(inputCredit) ||
        Object.keys(inputCredit).length !== slots.length || slots.some(slot => inputCredit[slot] !== 1)) {
        throw new Error('Unexpected stream acceptance');
      }
      this.accepted = true;
      for (const slot of slots) yield* this.produce(slot);
      return;
    }
    if (!this.accepted) throw new Error('Stream frame before acceptance');
    const { slot } = params;
    if (this.slots.includes(slot)) {
      if (method === '$/stream/credit' && params.credit === 1) yield* this.produce(slot);
      else if (method === '$/stream/stop') this.positions.delete(slot);
      else throw new Error('Unexpected input control');
      return;
    }
    if (slot !== '$out' || !this.output || this.closed) throw new Error('Unexpected stream slot');
    if (method === '$/stream/item') {
      if (!this.credit || params.seq !== this.received) throw new Error('Unexpected stream credit or sequence');
      this.checkSize(streamItemBytes(params));
      this.queue.push(params.data);
      this.received++;
      this.credit = false;
    } else if (method === '$/stream/complete' && params.count === this.received && !('error' in params)) {
      this.closed = true;
    } else {
      throw new Error('Unexpected output control or count');
    }
  }

  async result() {
    while (!this.reply) await this.client.read(false);
    if ('failure' in this) throw this.failure;
    const value = result(this.reply, this.id);
    if (!this.accepted || this.positions.size) throw new Error('Premature stream result');
    if (this.output && (!this.closed || value?.call !== this.call || value.count !== this.received)) {
      throw new Error('Expected matching output completion and final response');
    }
    return value;
  }

  release() {
    this.client.streams.delete(this.call);
    this.client.pending.delete(this.id);
  }
}

export class RpcClient {
  constructor(transport, maxBuffered = 64) {
    this.transport = transport;
    this.maxBuffered = maxBuffered;
    this.nextId = 1;
    this.nextCall = 1;
    this.activeCallbacks = 0;
    this.notifications = { active: 0, dropped: 0, failed: 0 };
    this.cancellations = { active: 0, dropped: 0, failed: 0 };
    this.pending = new Map();
    this.streams = new Map();
    this.handlers = new Map();
  }

  on(method, handler, afterReply) {
    this.handlers.set(method, { handler, afterReply });
  }

  send(message) {
    if ('failure' in this) throw this.failure;
    this.transport.send(message);
  }

  notify(method, params) {
    this.send(request(method, params));
  }

  start(method, params) {
    const id = this.nextId++;
    const pending = {};
    this.send(request(method, params, id));
    this.pending.set(id, pending);
    return {
      cancel: () => {
        if (!pending.reply) this.notify('$/cancelRequest', { id });
      },
      result: async () => {
        while (!pending.reply) await this.read(false);
        return result(pending.reply, id);
      },
    };
  }

  call(method, params) {
    return this.start(method, params).result();
  }

  negotiate() {
    this.negotiating ??= this.exchangeLimits();
    return this.negotiating;
  }

  async exchangeLimits() {
    const offer = { maxActiveStreams: Math.min(2, this.maxBuffered), maxItemBytes: 1024, window: 1 };
    const limits = await this.call('sharplink.capabilities', { extensions: ['streams/1'], ...offer });
    if (limits.extensions?.length !== 1 || limits.extensions[0] !== 'streams/1' ||
      Object.entries(offer).some(([key, max]) => !Number.isInteger(limits[key]) || limits[key] < 1 || limits[key] > max)) {
      throw new Error('Unexpected streams/1 capabilities');
    }
    this.limits = limits;
    return limits;
  }

  async streamDescriptor(inputs = {}, output = true) {
    await this.negotiate();
    return {
      version: 1, call: 'd:' + this.nextCall++, inputs: Object.keys(inputs), ...(output ? { outputCredit: 1 } : {}),
    };
  }

  async open(method, params, inputs, output) {
    const descriptor = await this.streamDescriptor(inputs, output);
    if (this.streams.size >= this.limits.maxActiveStreams) throw new Error('Too many active streams');
    const opening = new Stream(this, this.nextId++, descriptor, inputs);
    // Register before a callback's nested reader can consume accepted and the first item.
    this.pending.set(opening.id, opening);
    this.streams.set(opening.call, opening);
    try {
      this.send({ ...request(method, params, opening.id), _meta: { streams: descriptor } });
    } catch (error) {
      opening.release();
      throw error;
    }
    return opening;
  }

  // Explicit read() awaits a callback's reply. Requests share just the frame
  // dispatch: the callback itself may await any of their existing promises.
  async read(waitForCallback = true) {
    if ('failure' in this) throw this.failure;
    const frame = await (this.reading ??= this.dispatch());
    if (waitForCallback) await frame?.callback;
    if ('failure' in this) throw this.failure;
  }

  fail(error) {
    if ('failure' in this) return;
    this.failure = error;
    this.pending.clear();
    this.streams.clear();
    // A delayed callback write can fail while the reader waits for its parent.
    this.rejectRead?.(error);
    this.rejectRead = undefined;
    this.reading = undefined;
  }

  async dispatch() {
    try {
      const message = await new Promise((resolve, reject) => {
        this.rejectRead = reject;
        Promise.resolve(this.transport.receive()).then(resolve, reject);
      });
      this.rejectRead = undefined;
      this.reading = undefined;
      if ('failure' in this) throw this.failure;
      return this.route(message);
    } catch (error) {
      this.fail(error);
      throw error;
    }
  }

  route(message) {
    if (message.jsonrpc !== '2.0') throw new Error('Expected JSON-RPC 2.0');
    const { id, method, params = {} } = message;
    if (!('method' in message)) {
      const pending = this.pending.get(id);
      if (!pending) throw new Error('Unexpected response ID');
      this.pending.delete(id);
      pending.reply = message;
      return;
    }
    if (!('id' in message) && method.startsWith('$/stream/')) {
      const opening = this.streams.get(params.call);
      // A success can beat a consumer's cancel. Still process stop and
      // complete, but never restart an input or replace a local failure.
      if (opening && !opening.reply && !('failure' in opening)) {
        // Write outside validation. A failed transport may already have sent bytes.
        for (const [event, fields] of opening.responses(method, params)) opening.send(event, fields);
      }
      return;
    }
    const callback = this.handle(message).catch(error => this.fail(error));
    return { callback };
  }

  async handle({ id, method, params = {} }) {
    const { handler, afterReply } = this.handlers.get(method) ?? {};
    if (!handler) {
      if (id !== undefined) this.send({ jsonrpc: '2.0', id, error: { code: -32601, message: 'Method not found' } });
      return;
    }
    if (id === undefined) {
      // A notification has no response. Keep cancellation handlers available
      // even when requests and ordinary notifications await the same work.
      const stats = method === '$/cancelRequest' ? this.cancellations : this.notifications;
      if (stats.active >= this.maxBuffered) {
        stats.dropped++;
        return;
      }
      stats.active++;
      try { await handler(params); }
      catch { stats.failed++; }
      finally { stats.active--; }
      return;
    }
    if (this.activeCallbacks >= this.maxBuffered) {
      this.send({ jsonrpc: '2.0', id, error: { code: -32004, message: 'Too many callbacks' } });
      return;
    }
    this.activeCallbacks++;
    try {
      const reply = { jsonrpc: '2.0', id };
      try {
        reply.result = (await handler(params)) ?? null;
      } catch {
        reply.error = { code: -32603, message: 'Callback failed' };
      }
      try {
        this.send(reply);
      } catch (error) {
        if (!(error instanceof JsonEncodingError) || !('result' in reply)) throw error;
        this.send({ jsonrpc: '2.0', id, error: { code: -32603, message: 'Cannot encode callback result' } });
        return;
      }
      // Sending the parent cancellation before answering would cancel the callback too.
      if ('result' in reply && afterReply) await afterReply();
    } finally {
      this.activeCallbacks--;
    }
  }

  async upload(method, params, inputs) {
    const opening = await this.open(method, params, inputs, false);
    try {
      return await opening.result();
    } finally {
      opening.release();
    }
  }

  async *stream(method, params, inputs = {}) {
    const opening = await this.open(method, params, inputs, true);
    try {
      while (true) {
        while (!opening.queue.length && !opening.reply) await this.read(false);
        if (!opening.queue.length) {
          await opening.result();
          return;
        }
        let resumed = false;
        try {
          yield opening.queue.shift();
          resumed = true;
        } finally {
          if (!resumed) {
            opening.cancel();
            try {
              await opening.result();
            } catch (error) {
              if (!(error instanceof RpcError) || error.code !== -32001) throw error;
            }
          }
        }
        // Give callbacks with buffered replies a turn before granting more
        // credit. Never wait for one that may itself depend on the next item.
        if (this.activeCallbacks) await new Promise(resolve => setImmediate(resolve));
        if (!opening.closed && !opening.cancelling && !opening.reply) {
          opening.send('credit', { slot: '$out', credit: 1 });
          opening.credit = true;
        }
      }
    } finally {
      opening.release();
    }
  }
}
