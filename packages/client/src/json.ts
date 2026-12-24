// Lossless JSON parsing (RFC 8259). JSON.parse rounds integers beyond 2^53 and long decimals inside signal values;
// this parser keeps such numbers as LosslessNumber with their exact source text. It needs no JSON.parse source-text
// access, so it works on Node 20.

/**
 * A JSON number kept as its exact source text because a JavaScript `number` would change it, e.g. `9007199254740993`,
 * `1e19` or `0.10000000000000000555`. See {@link isExactNumber} for the rule. `JSON.stringify` writes the text as a JSON
 * string (see `toJSON`).
 */
export class LosslessNumber {
  /** Exact JSON source text, e.g. `"-9223372036854775808"`. */
  readonly value: string;

  constructor(value: string) {
    if (!NUMBER_PATTERN.test(value)) {
      throw new SyntaxError(`'${value}' is not a JSON number.`);
    }
    this.value = value;
  }

  /** True when the number is mathematically an integer, whatever its spelling (`12`, `1.20e1`, `1e19`). */
  get isInteger(): boolean {
    const decimal = canonicalDecimal(this.value);
    return decimal.digits === '0' || decimal.exponent >= 0;
  }

  /** Nearest double. Lossy by definition. */
  toNumber(): number {
    return Number(this.value);
  }

  /** Exact integer value. Throws `RangeError` for non-integers. */
  toBigInt(): bigint {
    const decimal = canonicalDecimal(this.value);
    if (decimal.digits === '0') {
      return 0n;
    }
    if (decimal.exponent < 0) {
      throw new RangeError(`${this.value} is not an integer.`);
    }
    if (decimal.exponent > MAX_BIGINT_EXPONENT) {
      throw new RangeError(`${this.value} is too large to expand into a BigInt.`);
    }
    const magnitude = BigInt(decimal.digits) * 10n ** BigInt(decimal.exponent);
    return decimal.negative ? -magnitude : magnitude;
  }

  toString(): string {
    return this.value;
  }

  /** Serializes as the exact text (a JSON string), because standard JSON.stringify cannot emit raw numbers. */
  toJSON(): string {
    return this.value;
  }
}

/** True for a {@link LosslessNumber}. */
export function isLosslessNumber(value: unknown): value is LosslessNumber {
  return value instanceof LosslessNumber;
}

/** Largest decimal exponent toBigInt() expands (guards against `1e1000000000`). */
const MAX_BIGINT_EXPONENT = 100_000;

const NUMBER_PATTERN = /^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$/;

// Keep representation metadata off the public object and let it expire with the observation.
const nonIntegerTokens = new WeakSet<object>();
export function hasNonIntegerToken(observation: object): boolean {
  return nonIntegerTokens.has(observation);
}

/** Parses JSON text. Numbers that do not round-trip through `Number` become {@link LosslessNumber}. */
export function parseJson(text: string): unknown {
  const parser = new Parser(text);
  parser.skipWhitespace();
  const value = parser.parseValue(0);
  parser.skipWhitespace();
  if (!parser.atEnd()) {
    parser.fail('Unexpected data after the JSON value');
  }
  return value;
}

/**
 * Decides whether a JSON number token may be delivered as the plain `number` `Number(text)`:
 *
 * - Mathematically integer tokens (any spelling: `12`, `1.2e1`, `1e19`) are plain numbers only when their magnitude is
 *   at most `Number.MAX_SAFE_INTEGER`. Every such integer is exactly representable, so `Number(text)` is the exact
 *   value. Larger integers are always {@link LosslessNumber}, even when a double happens to hold them exactly, so the
 *   result never depends on the spelling. This is decided on the digits, never on a converted double (`String(1e18 +
 *   128)` prints `1000000000000000100`, which is why comparing spellings is not enough for integers).
 * - Non-integer tokens are plain numbers only when the token's decimal value equals the shortest round-trip decimal of
 *   the nearest double (`String(Number(text))`), compared as normalized digits and exponent. Serializing the number then
 *   reproduces exactly the value that was sent. Every non-integer with at most 15 significant digits passes; tokens with
 *   more digits than the double can carry (e.g. `123456789012345678.5`, `0.10000000000000000555`) fail. A non-integer
 *   above 2^53 always fails, because doubles there have no fractional part.
 * - Non-finite results (`1e400`) and underflow to zero (`1e-400`) are always LosslessNumber.
 */
export function isExactNumber(text: string, number: number): boolean {
  if (!Number.isFinite(number)) {
    return false;
  }
  const decimal = canonicalDecimal(text);
  if (decimal.digits === 'NaN') {
    return false;
  }
  if (decimal.digits === '0') {
    return true;
  }
  if (decimal.exponent >= 0) {
    return !exceedsSafeInteger(decimal);
  }
  return sameDecimal(decimal, canonicalDecimal(numberToText(number)));
}

const MAX_SAFE = BigInt(Number.MAX_SAFE_INTEGER);

/** True when an integer decimal (exponent >= 0) has a magnitude above Number.MAX_SAFE_INTEGER. */
function exceedsSafeInteger(decimal: Decimal): boolean {
  // MAX_SAFE_INTEGER has 16 digits: anything with more integer digits is larger.
  if (decimal.digits.length + decimal.exponent > 16) {
    return true;
  }
  return BigInt(decimal.digits) * 10n ** BigInt(decimal.exponent) > MAX_SAFE;
}

const MAX_DEPTH = 512;

class Parser {
  readonly #text: string;
  #index = 0;

  constructor(text: string) {
    this.#text = text;
  }

  atEnd(): boolean {
    return this.#index >= this.#text.length;
  }

  fail(message: string): never {
    throw new SyntaxError(`${message} at position ${this.#index} of the JSON text.`);
  }

  skipWhitespace(): void {
    const text = this.#text;
    while (this.#index < text.length) {
      const c = text.charCodeAt(this.#index);
      if (c === 0x20 || c === 0x0a || c === 0x0d || c === 0x09) {
        this.#index++;
      } else {
        break;
      }
    }
  }

  parseValue(depth: number): unknown {
    if (depth > MAX_DEPTH) {
      this.fail('JSON nesting is too deep');
    }
    const c = this.#text[this.#index];
    switch (c) {
      case '{':
        return this.#parseObject(depth);
      case '[':
        return this.#parseArray(depth);
      case '"':
        return this.#parseString();
      case 't':
        return this.#literal('true', true);
      case 'f':
        return this.#literal('false', false);
      case 'n':
        return this.#literal('null', null);
      default:
        if (c === '-' || (c !== undefined && c >= '0' && c <= '9')) {
          return this.#parseNumber();
        }
        return this.fail(c === undefined ? 'Unexpected end of JSON' : `Unexpected character '${c}'`);
    }
  }

  #literal<T>(word: string, value: T): T {
    if (this.#text.startsWith(word, this.#index)) {
      this.#index += word.length;
      return value;
    }
    return this.fail('Invalid literal');
  }

  #parseObject(depth: number): Record<string, unknown> {
    const result: Record<string, unknown> = {};
    this.#index++;
    this.skipWhitespace();
    if (this.#text[this.#index] === '}') {
      this.#index++;
      return result;
    }
    for (;;) {
      if (this.#text[this.#index] !== '"') {
        this.fail('Expected a property name');
      }
      const key = this.#parseString();
      this.skipWhitespace();
      if (this.#text[this.#index] !== ':') {
        this.fail("Expected ':'");
      }
      this.#index++;
      this.skipWhitespace();
      const start = this.#index;
      const value = this.parseValue(depth + 1);
      if (key === 'value') {
        if (
          typeof value === 'number' &&
          Number.isInteger(value) &&
          /[.eE]/.test(this.#text.slice(start, this.#index))
        ) {
          nonIntegerTokens.add(result);
        } else {
          nonIntegerTokens.delete(result);
        }
      }
      if (key === '__proto__') {
        Object.defineProperty(result, key, { value, enumerable: true, configurable: true, writable: true });
      } else {
        result[key] = value;
      }
      this.skipWhitespace();
      const next = this.#text[this.#index];
      this.#index++;
      if (next === '}') {
        return result;
      }
      if (next !== ',') {
        this.#index--;
        this.fail("Expected ',' or '}'");
      }
      this.skipWhitespace();
    }
  }

  #parseArray(depth: number): unknown[] {
    const result: unknown[] = [];
    this.#index++;
    this.skipWhitespace();
    if (this.#text[this.#index] === ']') {
      this.#index++;
      return result;
    }
    for (;;) {
      result.push(this.parseValue(depth + 1));
      this.skipWhitespace();
      const next = this.#text[this.#index];
      this.#index++;
      if (next === ']') {
        return result;
      }
      if (next !== ',') {
        this.#index--;
        this.fail("Expected ',' or ']'");
      }
      this.skipWhitespace();
    }
  }

  #parseString(): string {
    const text = this.#text;
    let index = this.#index + 1;
    let result = '';
    let start = index;
    for (;;) {
      if (index >= text.length) {
        this.#index = index;
        this.fail('Unterminated string');
      }
      const c = text.charCodeAt(index);
      if (c === 0x22) {
        result += text.slice(start, index);
        this.#index = index + 1;
        return result;
      }
      if (c < 0x20) {
        this.#index = index;
        this.fail('Control character in string');
      }
      if (c !== 0x5c) {
        index++;
        continue;
      }
      result += text.slice(start, index);
      const escape = text[index + 1];
      switch (escape) {
        case '"':
        case '\\':
        case '/':
          result += escape;
          index += 2;
          break;
        case 'b':
          result += '\b';
          index += 2;
          break;
        case 'f':
          result += '\f';
          index += 2;
          break;
        case 'n':
          result += '\n';
          index += 2;
          break;
        case 'r':
          result += '\r';
          index += 2;
          break;
        case 't':
          result += '\t';
          index += 2;
          break;
        case 'u': {
          const hex = text.slice(index + 2, index + 6);
          if (!/^[0-9a-fA-F]{4}$/.test(hex)) {
            this.#index = index;
            this.fail('Invalid unicode escape');
          }
          result += String.fromCharCode(parseInt(hex, 16));
          index += 6;
          break;
        }
        default:
          this.#index = index;
          this.fail('Invalid escape');
      }
      start = index;
    }
  }

  #parseNumber(): number | LosslessNumber {
    const text = this.#text;
    const start = this.#index;
    let index = start;
    if (text[index] === '-') {
      index++;
    }
    if (text[index] === '0') {
      index++;
    } else if (isDigit(text[index]) && text[index] !== '0') {
      while (isDigit(text[index])) {
        index++;
      }
    } else {
      this.#index = index;
      this.fail('Invalid number');
    }
    if (text[index] === '.') {
      index++;
      if (!isDigit(text[index])) {
        this.#index = index;
        this.fail('Invalid number fraction');
      }
      while (isDigit(text[index])) {
        index++;
      }
    }
    if (text[index] === 'e' || text[index] === 'E') {
      index++;
      if (text[index] === '+' || text[index] === '-') {
        index++;
      }
      if (!isDigit(text[index])) {
        this.#index = index;
        this.fail('Invalid number exponent');
      }
      while (isDigit(text[index])) {
        index++;
      }
    }
    this.#index = index;
    const source = text.slice(start, index);
    const number = Number(source);
    return isExactNumber(source, number) ? number : new LosslessNumber(source);
  }
}

function isDigit(c: string | undefined): boolean {
  return c !== undefined && c >= '0' && c <= '9';
}

/** Sign, significant digits (no leading/trailing zeros) and decimal exponent of the last digit. */
export interface Decimal {
  readonly negative: boolean;
  readonly digits: string;
  readonly exponent: number;
}

export function canonicalDecimal(text: string): Decimal {
  const match = /^(-?)(\d+)(?:\.(\d+))?(?:[eE]([+-]?\d+))?$/.exec(text);
  if (!match) {
    return { negative: false, digits: 'NaN', exponent: 0 };
  }
  const fraction = match[3] ?? '';
  let digits = (match[2] ?? '') + fraction;
  let exponent = Number(match[4] ?? '0') - fraction.length;
  digits = digits.replace(/^0+/, '');
  if (digits === '') {
    return { negative: false, digits: '0', exponent: 0 };
  }
  const trailing = /0+$/.exec(digits)?.[0].length ?? 0;
  digits = digits.slice(0, digits.length - trailing);
  exponent += trailing;
  return { negative: match[1] === '-', digits, exponent };
}

function sameDecimal(a: Decimal, b: Decimal): boolean {
  return a.negative === b.negative && a.digits === b.digits && a.exponent === b.exponent;
}

/** Shortest round-trip text of a finite double, in a form canonicalDecimal accepts. */
function numberToText(number: number): string {
  // String() yields e.g. "1e+21", "1.5e-7" or "123.45"; all match the decimal pattern after removing '+'.
  return String(number).replace('e+', 'e');
}
