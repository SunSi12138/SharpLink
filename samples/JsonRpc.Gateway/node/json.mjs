// Keep 64-bit integers as JSON numbers without changing BigInt.prototype.
export const supportsInt64 = typeof JSON.rawJSON === 'function' &&
  JSON.parse('9007199254740993', (_, value, context) => context?.source === '9007199254740993');

function requireInt64() {
  if (!supportsInt64) {
    throw new RangeError('Large JSON integers require JSON.parse context.source and JSON.rawJSON (Node.js 22+)');
  }
}

function checked(value) {
  if (value < -9223372036854775808n || value > 18446744073709551615n) {
    throw new RangeError('Integer outside the Int64/UInt64 range');
  }
  return value;
}

// Only inspect text already accepted by JSON.parse. A value can contain
// nested members, delimiters and whitespace that re-encoding would change.
function memberText(text, name) {
  let depth = 0;
  let previous;
  let start;
  let found;
  for (const match of text.matchAll(/"(?:[^"\\]|\\.)*"|[{}\[\],:]|[^\s"{}\[\],:]+/g)) {
    const token = match[0];
    if (depth === 1) {
      if (token === ':' && JSON.parse(previous) === name) start = -1;
      else if (start === -1) start = match.index;
      else if (start !== undefined && (token === ',' || token === '}')) {
        found = text.slice(start, match.index).trimEnd();
        start = undefined;
      }
    }
    if (token === '{' || token === '[') depth++;
    if (token === '}' || token === ']') depth--;
    previous = token;
  }
  return found;
}

const itemSizes = new WeakMap();

export function streamItemBytes(params) {
  return itemSizes.get(params) ?? Buffer.byteLength(stringifyJson(params.data));
}

export function parseJson(text) {
  const message = JSON.parse(text, (_, value, context) => {
    if (typeof value !== 'number') return value;
    if (!Number.isFinite(value)) throw new RangeError('JSON number out of range');
    if (!Number.isInteger(value) || Number.isSafeInteger(value)) return value;
    const token = context?.source;
    // Without source text, numbers this large can only be doubles in the supported schema.
    if (!token && Math.abs(value) >= 1e21) return value;
    // A floating-point literal can round to an integer, even one outside the safe range.
    if (token && (token.includes('.') || token.includes('e') || token.includes('E'))) return value;
    requireInt64();
    // Limit the work before constructing a BigInt from untrusted input.
    if (token.length > 20) throw new RangeError('Integer outside the Int64/UInt64 range');
    return checked(BigInt(token));
  });
  if (message?.method === '$/stream/item' && Object.hasOwn(message.params ?? {}, 'data')) {
    const params = memberText(String(text), 'params');
    itemSizes.set(message.params, Buffer.byteLength(memberText(params, 'data')));
  }
  return message;
}

// Only failures before a transport writes any bytes can be answered with a different reply.
export class JsonEncodingError extends RangeError {}

function encodeNumber(_, value) {
  if (typeof value === 'bigint') {
    if (Number.isSafeInteger(Number(value))) return Number(value);
    requireInt64();
    return JSON.rawJSON(checked(value).toString());
  }
  if (typeof value === 'number' && !Number.isFinite(value)) throw new RangeError('JSON number out of range');
  // Number-to-string uses exponent notation at 1e21 and above.
  if (Number.isInteger(value) && !Number.isSafeInteger(value) && Math.abs(value) < 1e21) {
    throw new RangeError('Unsafe integer Number: pass a BigInt or construct one from the original decimal text');
  }
  return value;
}

export function stringifyJson(message) {
  try {
    return JSON.stringify(message, encodeNumber);
  } catch (cause) {
    throw new JsonEncodingError(cause?.message ?? 'Cannot encode JSON message', { cause });
  }
}
