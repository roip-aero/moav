import { compileSchema, isLosslessNumber, parseJson } from '@moav/client';
import type { SchemaCheck, SchemaViolation } from '@moav/client';

/** Violations listed at most; a longer list helps nobody fix an input. */
export const MAX_VIOLATIONS = 50;
const MAX_DEPTH = 32;

/** Keywords that constrain a value on their own, so each can be asked separately. */
const ASSERTIONS = [
  'type',
  'enum',
  'const',
  'format',
  'minimum',
  'maximum',
  'exclusiveMinimum',
  'exclusiveMaximum',
  'multipleOf',
  'minLength',
  'maxLength',
  'pattern',
  'minItems',
  'maxItems',
  'uniqueItems',
  'minProperties',
  'maxProperties',
];

type Json = Record<string, unknown>;

function isObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value) && !isLosslessNumber(value);
}

function escapePointer(name: string): string {
  return name.replace(/~/g, '~0').replace(/\//g, '~1');
}

/** Follows a reference within the document (`#/…`); anything else is left to the full check. */
function resolveLocal(root: unknown, ref: unknown): unknown {
  if (typeof ref !== 'string' || !ref.startsWith('#/')) {
    return undefined;
  }
  let node = root;
  for (const token of ref.slice(2).split('/')) {
    const key = token.replace(/~1/g, '/').replace(/~0/g, '~');
    if (typeof node !== 'object' || node === null || !Object.hasOwn(node, key)) {
      return undefined;
    }
    node = (node as Json)[key];
  }
  return node;
}

/**
 * Walks the applicators that are all required to hold (`properties`, `required`, `items`, `allOf`, local `$ref`) and
 * asks every assertion on its own, because the SDK's check stops at the first violation.
 */
function collect(
  root: unknown,
  node: unknown,
  value: unknown,
  path: string,
  depth: number,
  found: SchemaViolation[],
): void {
  if (depth > MAX_DEPTH || found.length >= MAX_VIOLATIONS) {
    return;
  }
  if (node === false) {
    found.push({ path, keyword: 'false' });
    return;
  }
  if (!isObject(node)) {
    return;
  }
  const visit = (child: unknown, instance: unknown, at: string): void =>
    collect(root, child, instance, at, depth + 1, found);
  if (node['$ref'] !== undefined) {
    visit(resolveLocal(root, node['$ref']), value, path);
  }
  if (Array.isArray(node['allOf'])) {
    for (const branch of node['allOf'] as unknown[]) visit(branch, value, path);
  }
  for (const keyword of ASSERTIONS) {
    if (node[keyword] === undefined) continue;
    try {
      if (compileSchema({ [keyword]: node[keyword] })(value)) {
        found.push({ path, keyword });
      }
    } catch {
      // Not judged alone; the full check still is.
    }
  }
  if (isObject(value)) {
    for (const name of Array.isArray(node['required']) ? (node['required'] as string[]) : []) {
      if (!Object.hasOwn(value, name)) {
        found.push({ path: `${path}/${escapePointer(name)}`, keyword: 'required' });
      }
    }
    const properties = isObject(node['properties']) ? node['properties'] : {};
    const patterns = isObject(node['patternProperties']) ? Object.keys(node['patternProperties']) : [];
    for (const [name, member] of Object.entries(value)) {
      const at = `${path}/${escapePointer(name)}`;
      if (Object.hasOwn(properties, name)) {
        visit(properties[name], member, at);
      } else if (!patterns.length && node['additionalProperties'] !== undefined) {
        if (node['additionalProperties'] === false) {
          found.push({ path: at, keyword: 'additionalProperties' });
        } else {
          visit(node['additionalProperties'], member, at);
        }
      }
    }
  }
  if (Array.isArray(value)) {
    const prefix = Array.isArray(node['prefixItems']) ? (node['prefixItems'] as unknown[]) : [];
    value.forEach((item, i) => visit(i < prefix.length ? prefix[i] : node['items'], item, `${path}/${i}`));
  }
}

export interface InputValidator {
  /** Every violation that can be located; empty for a valid instance. */
  (instance: unknown): readonly SchemaViolation[];
}

/** Throws `TypeError` for a schema the SDK cannot apply. */
export function inputValidator(schema: unknown): InputValidator {
  const check: SchemaCheck = compileSchema(schema);
  return (instance) => {
    const first = check(instance);
    if (!first) {
      return [];
    }
    const found: SchemaViolation[] = [];
    collect(schema, schema, instance, '', 0, found);
    if (!found.some((v) => v.path === first.path && v.keyword === first.keyword)) {
      // A failure only the full evaluation sees (`anyOf`, `not`, …).
      if (first.keyword !== 'required' || !found.length) found.push(first);
    }
    const unique = new Map(found.map((v) => [JSON.stringify([v.path, v.keyword]), v]));
    return [...unique.values()].slice(0, MAX_VIOLATIONS);
  };
}

/** A starting value for the editor: what the schema suggests, else the smallest plain value of the declared type. */
export function seedValue(schema: unknown, root: unknown = schema, depth = 0): unknown {
  if (!isObject(schema) || depth > 8) {
    return null;
  }
  for (const keyword of ['default', 'const']) {
    if (Object.hasOwn(schema, keyword)) return schema[keyword];
  }
  for (const keyword of ['examples', 'enum']) {
    const list = schema[keyword];
    if (Array.isArray(list) && list.length) return list[0] as unknown;
  }
  if (schema['$ref'] !== undefined) {
    return seedValue(resolveLocal(root, schema['$ref']), root, depth + 1);
  }
  const branch = [schema['oneOf'], schema['anyOf'], schema['allOf']].find((b) => Array.isArray(b) && b.length);
  const declared = schema['type'];
  const type = Array.isArray(declared) ? (declared[0] as unknown) : declared;
  if (type === undefined && !schema['properties'] && branch) {
    return seedValue((branch as unknown[])[0], root, depth + 1);
  }
  if (type === 'object' || (type === undefined && schema['properties'])) {
    const properties = isObject(schema['properties']) ? schema['properties'] : {};
    const required = Array.isArray(schema['required']) ? (schema['required'] as string[]) : [];
    const names = new Set([
      ...required,
      ...Object.keys(properties).filter((name) => {
        const property = properties[name];
        return isObject(property) && Object.hasOwn(property, 'default');
      }),
    ]);
    return Object.fromEntries([...names].map((name) => [name, seedValue(properties[name], root, depth + 1)]));
  }
  switch (type) {
    case 'array': {
      const count = typeof schema['minItems'] === 'number' ? Math.min(schema['minItems'], 20) : 0;
      return Array.from({ length: count }, () => seedValue(schema['items'], root, depth + 1));
    }
    case 'string':
      return '';
    case 'boolean':
      return false;
    case 'integer':
    case 'number':
      return seedNumber(schema);
    default:
      return null;
  }
}

function seedNumber(schema: Json): unknown {
  if (schema['minimum'] !== undefined) return schema['minimum'];
  const above = schema['exclusiveMinimum'];
  if (typeof above === 'number') return above + 1;
  const maximum = schema['maximum'];
  return typeof maximum === 'number' && maximum < 0 ? maximum : 0;
}

/** JSON text with exact numbers: a `LosslessNumber` is written as its digits, not as a string. */
export function jsonText(value: unknown, indent = 2): string {
  return write(value, indent, '');
}

function write(value: unknown, indent: number, margin: string, sorted = false): string {
  if (isLosslessNumber(value)) return value.value;
  if (typeof value !== 'object' || value === null) return JSON.stringify(value) ?? 'null';
  const inner = margin + ' '.repeat(indent);
  const open = indent ? `\n${inner}` : '';
  const close = indent ? `\n${margin}` : '';
  if (Array.isArray(value)) {
    const items = value.map((item) => write(item, indent, inner, sorted));
    return items.length ? `[${open}${items.join(`,${open}`)}${close}]` : '[]';
  }
  const names = Object.keys(value);
  if (sorted) names.sort();
  const members = names.map(
    (name) => `${JSON.stringify(name)}:${indent ? ' ' : ''}${write((value as Json)[name], indent, inner, sorted)}`,
  );
  return members.length ? `{${open}${members.join(`,${open}`)}${close}}` : '{}';
}

/** One text per JSON value, whatever its formatting or member order. */
export function canonicalText(value: unknown): string {
  return write(value, 0, '', true);
}

export type ParsedInput = { readonly value: unknown; readonly error?: never } | { readonly error: string };

export function parseInput(text: string): ParsedInput {
  try {
    return { value: parseJson(text) };
  } catch (error) {
    return { error: error instanceof Error ? error.message : String(error) };
  }
}
