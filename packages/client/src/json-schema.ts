// Strict JSON Schema Draft 2020-12 assertion for report payloads. It evaluates the output of parseJson directly:
// numbers (including LosslessNumber) are compared as exact decimals, never through a double, and no code is generated
// at runtime (no eval, so it works under a strict CSP). Formats follow gateway assertions; content keywords are annotations.
// References resolve within the schema document only; nothing is ever fetched.
import { canonicalDecimal, isLosslessNumber, type Decimal } from './json.js';

/** Why an instance does not satisfy a schema. */
export interface SchemaViolation {
  /** JSON Pointer of the offending instance location (`""` is the root). */
  readonly path: string;
  /** The keyword that failed. */
  readonly keyword: string;
}

/** Returns undefined for a valid instance, else the first violation. */
export type SchemaCheck = (instance: unknown) => SchemaViolation | undefined;

type Node = boolean | Record<string, unknown>;
interface Evaluated {
  readonly properties: Set<string>;
  readonly items: Set<number>;
}

const DIALECT = 'https://json-schema.org/draft/2020-12/schema';
const DEFAULT_BASE = 'urn:moav:anonymous-schema';
const MAX_DEPTH = 512;
const TYPES = ['null', 'boolean', 'object', 'array', 'number', 'string', 'integer'];
const SINGLE = [
  'additionalProperties',
  'propertyNames',
  'items',
  'contains',
  'not',
  'if',
  'then',
  'else',
  'unevaluatedItems',
  'unevaluatedProperties',
  'contentSchema',
];
const ARRAYS = ['allOf', 'anyOf', 'oneOf', 'prefixItems'];
const MAPS = ['properties', 'patternProperties', '$defs', 'definitions', 'dependentSchemas'];
const COUNTS = [
  'minLength',
  'maxLength',
  'minItems',
  'maxItems',
  'minContains',
  'maxContains',
  'minProperties',
  'maxProperties',
];
const BOUNDS = ['minimum', 'maximum', 'exclusiveMinimum', 'exclusiveMaximum', 'multipleOf'];

/** Prepares a schema. Throws `TypeError` for a schema this evaluator cannot apply faithfully (never guesses). */
export function compileSchema(schema: unknown): SchemaCheck {
  const bases = new Map<object, string>();
  const resources = new Map<string, Node>();
  const anchors = new Map<string, Node>();
  const dynamicAnchors = new Map<string, Node>();
  const references: { ref: string; base: string }[] = [];
  const patterns = new Map<string, RegExp>();

  const bad = (problem: string): never => {
    throw new TypeError(`Unsupported JSON Schema: ${problem}.`);
  };
  const regex = (source: string): RegExp => {
    let compiled = patterns.get(source);
    if (!compiled) {
      try {
        compiled = new RegExp(source, 'u');
      } catch {
        try {
          compiled = new RegExp(source);
        } catch {
          return bad(`invalid regular expression '${source}'`);
        }
      }
      patterns.set(source, compiled);
    }
    return compiled;
  };
  const resolveUri = (ref: string, base: string): { resource: string; fragment: string } => {
    let url: URL;
    try {
      url = new URL(ref, base);
    } catch {
      return bad(`reference '${ref}' cannot be resolved against '${base}'`);
    }
    const fragment = url.hash.slice(1);
    url.hash = '';
    return { resource: url.href.replace(/#$/, ''), fragment: decodeURIComponent(fragment) };
  };

  function index(value: unknown, inherited: string): void {
    if (typeof value === 'boolean') return;
    if (!isObject(value)) bad('a schema must be an object or a boolean');
    const node = value as Record<string, unknown>;
    if (bases.has(node)) return;
    let base = inherited;
    if (node['$schema'] !== undefined && String(node['$schema']).replace(/#$/, '') !== DIALECT)
      bad(`dialect '${String(node['$schema'])}' is not Draft 2020-12`);
    if (node['$id'] !== undefined) {
      if (typeof node['$id'] !== 'string') bad('$id must be a string');
      base = resolveUri(node['$id'] as string, inherited).resource;
      resources.set(base, node);
    }
    bases.set(node, base);
    for (const key of ['$anchor', '$dynamicAnchor']) {
      const name = node[key];
      if (name === undefined) continue;
      if (typeof name !== 'string') bad(`${key} must be a string`);
      anchors.set(`${base}#${name as string}`, node);
      if (key === '$dynamicAnchor') dynamicAnchors.set(`${base}#${name as string}`, node);
    }
    for (const key of ['$ref', '$dynamicRef']) {
      if (node[key] === undefined) continue;
      if (typeof node[key] !== 'string') bad(`${key} must be a string`);
      references.push({ ref: node[key] as string, base });
    }
    checkKeywords(node);
    for (const key of SINGLE) if (node[key] !== undefined) index(node[key], base);
    for (const key of ARRAYS) {
      if (node[key] === undefined) continue;
      if (!Array.isArray(node[key])) bad(`${key} must be an array`);
      for (const child of node[key] as unknown[]) index(child, base);
    }
    for (const key of MAPS) {
      if (node[key] === undefined) continue;
      if (!isObject(node[key])) bad(`${key} must be an object`);
      for (const child of Object.values(node[key] as object)) index(child, base);
    }
    for (const source of Object.keys((node['patternProperties'] as object | undefined) ?? {})) regex(source);
  }

  function checkKeywords(node: Record<string, unknown>): void {
    const format = node['format'];
    if (format !== undefined && (typeof format !== 'string' || unsupportedFormats.has(format)))
      bad(`unsupported format '${String(format)}'`);
    const type = node['type'];
    if (type !== undefined && !(Array.isArray(type) ? type : [type]).every((t) => TYPES.includes(t as string)))
      bad('unknown type');
    for (const key of COUNTS) {
      const limit = node[key];
      if (limit !== undefined && !(typeof limit === 'number' && Number.isSafeInteger(limit) && limit >= 0))
        bad(`${key} must be a non-negative integer`);
    }
    for (const key of BOUNDS) {
      if (node[key] !== undefined && !isNumber(node[key])) bad(`${key} must be a number`);
    }
    const step = node['multipleOf'];
    if (step !== undefined && (decimal(step).negative || decimal(step).digits === '0'))
      bad('multipleOf must be positive');
    if (node['pattern'] !== undefined) {
      if (typeof node['pattern'] !== 'string') bad('pattern must be a string');
      regex(node['pattern'] as string);
    }
    if (node['enum'] !== undefined && !Array.isArray(node['enum'])) bad('enum must be an array');
    const strings = (value: unknown) => Array.isArray(value) && value.every((v) => typeof v === 'string');
    if (node['required'] !== undefined && !strings(node['required'])) bad('required must list strings');
    const dependent = node['dependentRequired'];
    if (dependent !== undefined && !(isObject(dependent) && Object.values(dependent as object).every(strings)))
      bad('dependentRequired must map to string lists');
    if (node['uniqueItems'] !== undefined && typeof node['uniqueItems'] !== 'boolean')
      bad('uniqueItems must be a boolean');
  }

  /** The schema a reference names, with the resource it lives in. */
  function target(ref: string, base: string): { node: Node; resource: string; fragment: string } {
    const { resource, fragment } = resolveUri(ref, base);
    let node = resources.get(resource);
    if (node === undefined) return bad(`reference '${ref}' is not part of the schema document`);
    if (fragment.startsWith('/')) {
      let scope = resource;
      let value: unknown = node;
      for (const token of fragment.slice(1).split('/')) {
        const key = token.replace(/~1/g, '/').replace(/~0/g, '~');
        if (typeof value !== 'object' || value === null || !Object.hasOwn(value, key))
          return bad(`reference '${ref}' points nowhere`);
        value = (value as Record<string, unknown>)[key];
        scope = (typeof value === 'object' && value !== null ? bases.get(value) : undefined) ?? scope;
      }
      // A pointer may reach a location that no applicator keyword covers.
      index(value, scope);
      node = value as Node;
    } else if (fragment !== '') {
      node = anchors.get(`${resource}#${fragment}`);
      if (node === undefined) return bad(`reference '${ref}' names an unknown anchor`);
    }
    return { node, resource, fragment };
  }

  if (typeof schema !== 'boolean' && !isObject(schema)) bad('a schema must be an object or a boolean');
  const root = schema as Node;
  resources.set(DEFAULT_BASE, root);
  index(root, DEFAULT_BASE);
  const rootBase = typeof root === 'boolean' ? DEFAULT_BASE : (bases.get(root) as string);
  // Resolve every reference now, so a broken schema fails before any payload is judged. The list grows while pointers
  // index new locations.
  for (const { ref, base } of references) target(ref, base);

  let failure: SchemaViolation | undefined;

  function evaluate(node: Node, value: unknown, path: string, scope: string[], depth: number): Evaluated | undefined {
    if (depth > MAX_DEPTH) return bad('evaluation is nested too deeply (recursive reference)');
    const seen: Evaluated = { properties: new Set(), items: new Set() };
    let valid = true;
    const fail = (keyword: string) => {
      valid = false;
      failure ??= { path, keyword };
    };
    if (node === true) return seen;
    if (node === false) {
      fail('false');
      return undefined;
    }
    const base = bases.get(node) as string;
    const dynamic = scope.at(-1) === base ? scope : [...scope, base];
    const child = (schema: unknown, instance: unknown, at: string) =>
      evaluate(schema as Node, instance, at, dynamic, depth + 1);
    /** Evaluates an in-place applicator branch without letting its failure become this schema's failure. */
    const attempt = (schema: unknown, instance: unknown = value, at: string = path) => {
      const before = failure;
      const result = child(schema, instance, at);
      failure = before;
      return result;
    };
    const merge = (result: Evaluated | undefined) => {
      if (!result) return false;
      for (const p of result.properties) seen.properties.add(p);
      for (const i of result.items) seen.items.add(i);
      return true;
    };
    const apply = (schema: unknown) => {
      if (!merge(child(schema, value, path))) valid = false;
    };

    if (node['$ref'] !== undefined) apply(target(node['$ref'] as string, base).node);
    if (node['$dynamicRef'] !== undefined) {
      const found = target(node['$dynamicRef'] as string, base);
      let next = found.node;
      if (typeof next !== 'boolean' && found.fragment !== '' && next['$dynamicAnchor'] === found.fragment) {
        const outer = dynamic.find((resource) => dynamicAnchors.has(`${resource}#${found.fragment}`));
        if (outer !== undefined) next = dynamicAnchors.get(`${outer}#${found.fragment}`) as Node;
      }
      apply(next);
    }

    const type = node['type'];
    if (type !== undefined && !(Array.isArray(type) ? type : [type]).some((t) => hasType(value, t as string)))
      fail('type');
    if (Object.hasOwn(node, 'const') && !equal(node['const'], value)) fail('const');
    if (node['enum'] !== undefined && !(node['enum'] as unknown[]).some((e) => equal(e, value))) fail('enum');

    if (isNumber(value)) {
      const actual = decimal(value);
      if (!numericFormat(node['format'], actual)) fail('format');
      const against = (key: string) => (node[key] === undefined ? undefined : compare(actual, decimal(node[key])));
      if ((against('minimum') ?? 0) < 0) fail('minimum');
      if ((against('maximum') ?? 0) > 0) fail('maximum');
      if ((against('exclusiveMinimum') ?? 1) <= 0) fail('exclusiveMinimum');
      if ((against('exclusiveMaximum') ?? -1) >= 0) fail('exclusiveMaximum');
      if (node['multipleOf'] !== undefined && !isMultiple(actual, decimal(node['multipleOf']))) fail('multipleOf');
    }

    if (typeof value === 'string') {
      const length = node['minLength'] !== undefined || node['maxLength'] !== undefined ? [...value].length : 0;
      if (!textFormat(node['format'], value)) fail('format');
      if (node['minLength'] !== undefined && length < (node['minLength'] as number)) fail('minLength');
      if (node['maxLength'] !== undefined && length > (node['maxLength'] as number)) fail('maxLength');
      if (node['pattern'] !== undefined && !regex(node['pattern'] as string).test(value)) fail('pattern');
    }

    for (const branch of (node['allOf'] as unknown[] | undefined) ?? []) apply(branch);
    for (const key of ['anyOf', 'oneOf'] as const) {
      if (node[key] === undefined) continue;
      // Every branch is evaluated: each successful one contributes annotations.
      const matches = (node[key] as unknown[]).filter((branch) => merge(attempt(branch))).length;
      if (matches === 0 || (key === 'oneOf' && matches > 1)) fail(key);
    }
    if (node['not'] !== undefined && attempt(node['not'])) fail('not');
    if (node['if'] !== undefined) {
      const condition = merge(attempt(node['if']));
      const branch = node[condition ? 'then' : 'else'];
      if (branch !== undefined) apply(branch);
    }

    if (Array.isArray(value)) {
      const prefix = (node['prefixItems'] as unknown[] | undefined) ?? [];
      value.forEach((item, i) => {
        const schema = i < prefix.length ? prefix[i] : node['items'];
        if (schema === undefined) return;
        if (!child(schema, item, `${path}/${i}`)) valid = false;
        seen.items.add(i);
      });
      if (node['contains'] !== undefined) {
        let matches = 0;
        value.forEach((item, i) => {
          if (!attempt(node['contains'], item, `${path}/${i}`)) return;
          matches++;
          seen.items.add(i);
        });
        if (matches < ((node['minContains'] as number | undefined) ?? 1)) fail('contains');
        if (node['maxContains'] !== undefined && matches > (node['maxContains'] as number)) fail('maxContains');
      }
      if (node['minItems'] !== undefined && value.length < (node['minItems'] as number)) fail('minItems');
      if (node['maxItems'] !== undefined && value.length > (node['maxItems'] as number)) fail('maxItems');
      if (node['uniqueItems'] === true && value.some((a, i) => value.slice(i + 1).some((b) => equal(a, b))))
        fail('uniqueItems');
      if (node['unevaluatedItems'] !== undefined) {
        value.forEach((item, i) => {
          if (seen.items.has(i)) return;
          if (!child(node['unevaluatedItems'], item, `${path}/${i}`)) valid = false;
          seen.items.add(i);
        });
      }
    }

    if (isObject(value)) {
      const object = value as Record<string, unknown>;
      const names = Object.keys(object);
      const at = (name: string) => `${path}/${name.replace(/~/g, '~0').replace(/\//g, '~1')}`;
      for (const name of (node['required'] as string[] | undefined) ?? [])
        if (!Object.hasOwn(object, name)) fail('required');
      for (const [name, needed] of Object.entries((node['dependentRequired'] as object | undefined) ?? {}))
        if (Object.hasOwn(object, name) && !(needed as string[]).every((n) => Object.hasOwn(object, n)))
          fail('dependentRequired');
      for (const [name, schema] of Object.entries((node['dependentSchemas'] as object | undefined) ?? {}))
        if (Object.hasOwn(object, name)) apply(schema);
      if (node['minProperties'] !== undefined && names.length < (node['minProperties'] as number))
        fail('minProperties');
      if (node['maxProperties'] !== undefined && names.length > (node['maxProperties'] as number))
        fail('maxProperties');
      const properties = (node['properties'] as Record<string, unknown> | undefined) ?? {};
      const matching = Object.entries((node['patternProperties'] as object | undefined) ?? {});
      for (const name of names) {
        if (node['propertyNames'] !== undefined && !child(node['propertyNames'], name, at(name))) valid = false;
        const schemas: unknown[] = Object.hasOwn(properties, name) ? [properties[name]] : [];
        for (const [source, schema] of matching) if (regex(source).test(name)) schemas.push(schema);
        if (!schemas.length && node['additionalProperties'] !== undefined) schemas.push(node['additionalProperties']);
        for (const schema of schemas) {
          if (!child(schema, object[name], at(name))) valid = false;
          seen.properties.add(name);
        }
      }
      if (node['unevaluatedProperties'] !== undefined) {
        for (const name of names) {
          if (seen.properties.has(name)) continue;
          if (!child(node['unevaluatedProperties'], object[name], at(name))) valid = false;
          seen.properties.add(name);
        }
      }
    }
    return valid ? seen : undefined;
  }

  return (instance) => {
    failure = undefined;
    return evaluate(root, instance, '', [rootBase], 0) ? undefined : (failure ?? { path: '', keyword: 'schema' });
  };
}

function isNumber(value: unknown): boolean {
  return (typeof value === 'number' && Number.isFinite(value)) || isLosslessNumber(value);
}

function isObject(value: unknown): boolean {
  return typeof value === 'object' && value !== null && !Array.isArray(value) && !isLosslessNumber(value);
}

function hasType(value: unknown, type: string): boolean {
  switch (type) {
    case 'null':
      return value === null;
    case 'array':
      return Array.isArray(value);
    case 'object':
      return isObject(value);
    case 'number':
      return isNumber(value);
    case 'integer': {
      if (!isNumber(value)) return false;
      const { digits, exponent } = decimal(value);
      return digits === '0' || exponent >= 0;
    }
    default:
      return typeof value === type;
  }
}

// Formats asserted by the gateway for which the SDK has no equivalent evaluator.
// Reject during preparation so a failed assertion cannot turn into success under 'not'.
const unsupportedFormats = new Set([
  'duration',
  'email',
  'idn-email',
  'hostname',
  'idn-hostname',
  'ipv6',
  'uri',
  'uri-reference',
  'iri',
  'iri-reference',
  'uri-template',
  'json-pointer',
  'relative-json-pointer',
  'regex',
  'half',
]);

function numericFormat(format: unknown, value: Decimal): boolean {
  if (typeof format !== 'string') return true;
  if (format === 'decimal')
    return compare({ ...value, negative: false }, canonicalDecimal('79228162514264337593543950335')) <= 0;
  const integer = /^(u?)int(16|32|64|128)$/.exec(format);
  if (!integer && format !== 'byte' && format !== 'sbyte') return true;
  if (value.digits === '0') return true;
  if (value.exponent < 0) return false;
  const unsigned = integer ? integer[1] === 'u' : format === 'byte';
  const bits = integer ? Number(integer[2]) : 8;
  const limit = 1n << BigInt(unsigned ? bits : bits - 1);
  return (
    compare(value, canonicalDecimal(unsigned ? '0' : String(-limit))) >= 0 &&
    compare(value, canonicalDecimal(String(limit))) < 0
  );
}

function validDate(value: string): boolean {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return false;
  const date = new Date(value + 'T00:00:00Z');
  return Number.isFinite(date.getTime()) && date.toISOString().slice(0, 10) === value;
}

function validTime(value: string, withDate: boolean): boolean {
  const parts = /^([01]\d|2[0-3]):([0-5]\d):([0-5]\d|60)(?:\.\d+)?(?:[Zz]|([+-])([01]\d|2[0-3]):([0-5]\d))$/.exec(
    value,
  );
  if (!parts) return false;
  if (parts[3] !== '60') return true;
  const local = Number(parts[1]) * 60 + Number(parts[2]);
  const offset = parts[4] ? (parts[4] === '-' ? -1 : 1) * (Number(parts[5]) * 60 + Number(parts[6])) : 0;
  if ((local - offset + 1440) % 1440 !== 1439) return false;
  if (withDate) throw new TypeError('Unsupported date-time leap second');
  return true;
}

function textFormat(format: unknown, value: string): boolean {
  switch (format) {
    case 'date':
      return validDate(value);
    case 'time':
      return validTime(value, false);
    case 'date-time':
      return (
        (value[10] === 'T' || value[10] === 't') && validDate(value.slice(0, 10)) && validTime(value.slice(11), true)
      );
    case 'uuid':
      return /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value);
    case 'ipv4':
      return /^(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)$/.test(value);
    default:
      return true;
  }
}

function decimal(value: unknown): Decimal {
  // String(number) is the shortest round-trip text, which parseJson guarantees equals the wire token.
  return canonicalDecimal(isLosslessNumber(value) ? value.value : String(value));
}

function compare(a: Decimal, b: Decimal): number {
  const sign = (d: Decimal) => (d.digits === '0' ? 0 : d.negative ? -1 : 1);
  if (sign(a) !== sign(b) || sign(a) === 0) return Math.sign(sign(a) - sign(b));
  let order = Math.sign(a.digits.length + a.exponent - (b.digits.length + b.exponent));
  if (order === 0) {
    const width = Math.max(a.digits.length, b.digits.length);
    const left = a.digits.padEnd(width, '0');
    const right = b.digits.padEnd(width, '0');
    order = left === right ? 0 : left < right ? -1 : 1;
  }
  return order * sign(a);
}

/** Whether `value / step` is an integer, without expanding large exponents. */
function isMultiple(value: Decimal, step: Decimal): boolean {
  if (value.digits === '0') return true;
  const shift = value.exponent - step.exponent;
  const dividend = BigInt(value.digits);
  const divisor = BigInt(step.digits);
  if (shift < 0) {
    // The value has no trailing zeros, so it cannot absorb a negative power of ten.
    return -shift <= value.digits.length && dividend % (divisor * 10n ** BigInt(-shift)) === 0n;
  }
  let power = 1n;
  let square = 10n % divisor;
  for (let n = BigInt(shift); n > 0n; n >>= 1n) {
    if (n & 1n) power = (power * square) % divisor;
    square = (square * square) % divisor;
  }
  return ((dividend % divisor) * power) % divisor === 0n;
}

/** JSON equality: numbers by mathematical value, objects regardless of member order. */
function equal(a: unknown, b: unknown): boolean {
  if (isNumber(a) || isNumber(b)) return isNumber(a) && isNumber(b) && compare(decimal(a), decimal(b)) === 0;
  if (Array.isArray(a))
    return Array.isArray(b) && a.length === b.length && a.every((item, i) => equal(item, b[i] as unknown));
  if (isObject(a)) {
    if (!isObject(b)) return false;
    const keys = Object.keys(a as object);
    return (
      keys.length === Object.keys(b as object).length &&
      keys.every(
        (k) =>
          Object.hasOwn(b as object, k) && equal((a as Record<string, unknown>)[k], (b as Record<string, unknown>)[k]),
      )
    );
  }
  return a === b;
}
