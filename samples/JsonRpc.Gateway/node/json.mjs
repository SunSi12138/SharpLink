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

export function parseJson(text) {
  return JSON.parse(text, (_, value, context) => {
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
