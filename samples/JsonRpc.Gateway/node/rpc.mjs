import { JsonEncodingError } from './json.mjs';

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

export class RpcClient {
  constructor(transport, maxBuffered = 64) {
    this.transport = transport;
    this.maxBuffered = maxBuffered;
    this.nextId = 1;
    this.activeCallbacks = 0;
    this.pending = new Map();
    this.streams = new Map();
    this.handlers = new Map();
  }

  on(method, handler, afterReply) {
    this.handlers.set(method, { handler, afterReply });
  }

  notify(method, params) {
    this.transport.send(request(method, params));
  }

  start(method, params, streaming = false) {
    const id = this.nextId++;
    const pending = { streaming };
    this.transport.send(request(method, params, id));
    this.pending.set(id, pending);
    return {
      cancel: () => {
        if (!pending.reply) this.notify('$/cancelRequest', { id });
      },
      result: async () => {
        while (!pending.reply) await this.read();
        return result(pending.reply, id);
      },
    };
  }

  call(method, params) {
    return this.start(method, params).result();
  }

  // A shared in-flight read lets Promise.all wait for out-of-order replies.
  read() {
    this.reading ??= this.dispatch();
    return this.reading;
  }

  async dispatch() {
    let message;
    try {
      message = await this.transport.receive();
    } finally {
      // Only the transport read is exclusive. A callback may await a new call on this peer.
      this.reading = undefined;
    }
    if (message.jsonrpc !== '2.0') throw new Error('Expected JSON-RPC 2.0');
    const { id, method, params = {} } = message;
    if (!('method' in message)) {
      const pending = this.pending.get(id);
      if (!pending) throw new Error('Unexpected response ID');
      this.pending.delete(id);
      if (pending.streaming && 'result' in message) this.streams.set(message.result.streamId, []);
      pending.reply = message;
      return;
    }
    const { handler, afterReply } = this.handlers.get(method) ?? {};
    if ('id' in message) {
      const reply = { jsonrpc: '2.0', id };
      if (!handler) {
        reply.error = { code: -32601, message: 'Method not found' };
      } else if (this.activeCallbacks >= this.maxBuffered) {
        reply.error = { code: -32004, message: 'Too many callbacks' };
      } else {
        try {
          reply.result = (await this.invoke(handler, params)) ?? null;
        } catch {
          reply.error = { code: -32603, message: 'Callback failed' };
        }
      }
      try {
        this.transport.send(reply);
      } catch (error) {
        if (!(error instanceof JsonEncodingError) || !('result' in reply)) throw error;
        this.transport.send({ jsonrpc: '2.0', id, error: { code: -32603, message: 'Cannot encode callback result' } });
        return;
      }
      // Sending the parent cancellation before answering would cancel the callback too.
      if ('result' in reply && afterReply) await afterReply();
    } else if (['$/stream/item', '$/stream/complete'].includes(method)) {
      const queue = this.streams.get(params.streamId);
      if (!queue || queue.length >= this.maxBuffered) throw new Error('Invalid stream or buffer full');
      queue.push(message);
    } else if (handler) {
      if (this.activeCallbacks >= this.maxBuffered) throw new Error('Too many callbacks');
      await this.invoke(handler, params);
    }
  }

  async invoke(handler, params) {
    this.activeCallbacks++;
    try {
      return await handler(params);
    } finally {
      this.activeCallbacks--;
    }
  }

  async *stream(method, params) {
    const { streamId } = await this.start(method, params, true).result();
    const queue = this.streams.get(streamId);
    let received = 0;
    let complete = false;
    try {
      while (true) {
        while (!queue.length) await this.read();
        const { method: kind, params: frame } = queue.shift();
        if (kind === '$/stream/complete') {
          complete = true;
          if (frame.count !== received) throw new Error('Unexpected stream count');
          if (frame.error) throw new RpcError(frame.error);
          return;
        }
        if (frame.seq !== received++) throw new Error('Unexpected stream sequence');
        yield frame.data;
        this.notify('$/stream/credit', { streamId, credit: 1 });
      }
    } finally {
      try {
        if (!complete) {
          this.notify('$/stream/cancel', { streamId });
          while (true) {
            if (!queue.length) await this.read();
            else if (queue.shift().method === '$/stream/complete') break;
          }
        }
      } finally {
        this.streams.delete(streamId);
      }
    }
  }
}
