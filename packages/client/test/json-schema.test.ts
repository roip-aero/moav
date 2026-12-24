import { parity } from './parity.js';
import { describe, expect, it } from 'vitest';
import { compileSchema, parseJson } from '../src/index.js';

/** Schema and instance are JSON text so numbers take the same lossless path as wire payloads. */
function valid(schema: string, instance: string): boolean {
  return compileSchema(parseJson(schema))(parseJson(instance)) === undefined;
}

/** A closed variant of an open recursive tree (the 2020-12 `$dynamicRef` extension pattern). */
const strictTree = {
  $id: 'https://schemas.test/strict',
  $dynamicAnchor: 'node',
  $ref: 'tree',
  unevaluatedProperties: false,
  $defs: {
    tree: {
      $id: 'tree',
      $dynamicAnchor: 'node',
      properties: { children: { items: { $dynamicRef: '#node' } }, data: {} },
    },
  },
};

const cases: [string, string, string[], string[]][] = [
  ['type', '{"type":["integer","null"]}', ['1', '1.0', '1e2', 'null', '1e400'], ['1.5', '"1"', '{}']],
  ['object is not array', '{"type":"object"}', ['{}'], ['[]', 'null', '1e400']],
  [
    'required and closed',
    '{"required":["a"],"properties":{"a":{}},"additionalProperties":false}',
    ['{"a":1}'],
    ['{}', '{"a":1,"b":2}'],
  ],
  ['inherited names are not properties', '{"required":["toString"]}', ['{"toString":1}'], ['{}']],
  [
    'patternProperties',
    '{"patternProperties":{"^x":{"type":"string"}},"additionalProperties":{"type":"number"}}',
    ['{"xa":"s","b":1}'],
    ['{"xa":1}', '{"b":"s"}'],
  ],
  ['propertyNames', '{"propertyNames":{"maxLength":2}}', ['{"ab":1}'], ['{"abc":1}']],
  [
    'dependencies',
    '{"dependentRequired":{"a":["b"]},"dependentSchemas":{"c":{"required":["d"]}}}',
    ['{}', '{"a":1,"b":1}'],
    ['{"a":1}', '{"c":1}'],
  ],
  ['property counts', '{"minProperties":1,"maxProperties":1}', ['{"a":1}'], ['{}', '{"a":1,"b":1}']],
  ['strings', '{"minLength":2,"maxLength":2,"pattern":"^\\\\p{L}|😀"}', ['"ab"', '"😀😀"'], ['"a"', '"abc"', '"12"']],
  [
    'prefixItems and items',
    '{"prefixItems":[{"type":"string"}],"items":{"type":"number"}}',
    ['[]', '["a",1]'],
    ['[1]', '["a","b"]'],
  ],
  [
    'contains',
    '{"contains":{"const":1},"minContains":2,"maxContains":3}',
    ['[1,1.0]', '[1,2,1]'],
    ['[1]', '[1,1,1,1]'],
  ],
  ['item counts', '{"minItems":1,"maxItems":2}', ['[1]'], ['[]', '[1,2,3]']],
  ['uniqueItems', '{"uniqueItems":true}', ['[1,"1",[1],{"a":1}]'], ['[1,1.0]', '[{"a":1,"b":2},{"b":2,"a":1}]']],
  [
    'const and enum',
    '{"anyOf":[{"const":{"a":[1]}},{"enum":[null,false]}]}',
    ['{"a":[1.0]}', 'null', 'false'],
    ['0', '{"a":[1,1]}'],
  ],
  ['oneOf and not', '{"oneOf":[{"type":"integer"},{"minimum":2}],"not":{"const":7}}', ['1', '2.5'], ['3', '1.5', '7']],
  [
    'conditional',
    '{"if":{"type":"string"},"then":{"minLength":1},"else":{"type":"number"}}',
    ['"a"', '1'],
    ['""', 'true'],
  ],
  [
    'exact bounds',
    '{"maximum":9007199254740993,"exclusiveMinimum":0.1}',
    ['9007199254740993', '0.10000000000000000001'],
    ['9007199254740994', '0.1'],
  ],
  [
    'exact const',
    '{"const":18446744073709551615}',
    ['18446744073709551615', '1.8446744073709551615e19'],
    ['18446744073709551614', '18446744073709551616'],
  ],
  ['exact integer', '{"type":"integer"}', ['100000000000000000000.0'], ['1.0000000000000000000001']],
  ['decimal multipleOf', '{"multipleOf":0.01}', ['0', '0.07', '-12.30', '1e308'], ['0.075', '1e-400']],
  ['large multipleOf', '{"multipleOf":3}', ['3e400'], ['1e400']],
  [
    '$defs and pointers',
    '{"$defs":{"a/b":{"type":"string"}},"properties":{"x":{"$ref":"#/$defs/a~1b"}}}',
    ['{"x":"s"}'],
    ['{"x":1}'],
  ],
  [
    'recursive $ref with $id',
    '{"$id":"urn:test:tree","type":"object","properties":{"next":{"$ref":"urn:test:tree"}},"additionalProperties":false}',
    ['{"next":{"next":{}}}'],
    ['{"next":{"other":1}}'],
  ],
  [
    'anchors and embedded resources',
    '{"$id":"https://schemas.test/root","$ref":"child#leaf","$defs":{"c":{"$id":"child","$defs":{"l":{"$anchor":"leaf","type":"null"}}}}}',
    ['null'],
    ['1'],
  ],
  ['$dynamicRef overrides', JSON.stringify(strictTree), ['{"children":[{"data":1}]}'], ['{"children":[{"daat":1}]}']],
  [
    'unevaluatedProperties',
    '{"allOf":[{"properties":{"a":{}}}],"anyOf":[{"required":["b"],"properties":{"b":{}}},{"properties":{"c":{}}}],"unevaluatedProperties":false}',
    ['{"a":1,"b":1,"c":1}'],
    ['{"d":1}', '{"a":1,"b":1,"d":1}'],
  ],
  [
    'annotations of failed branches are dropped',
    '{"anyOf":[{"properties":{"a":{"type":"string"}}},{}],"unevaluatedProperties":false}',
    ['{"a":"s"}'],
    ['{"a":1}'],
  ],
  [
    'unevaluatedItems',
    '{"prefixItems":[{}],"contains":{"type":"string"},"unevaluatedItems":false}',
    ['[1,"a"]'],
    ['[1,"a",2]'],
  ],
  ['date-time is asserted', '{"format":"date-time"}', [], ['"nonsense"']],
  ['boolean subschemas', '{"properties":{"a":false,"b":true}}', ['{"b":1}'], ['{"a":1}']],
];

describe('strict Draft 2020-12 evaluation', () => {
  it.each(cases)('%s', (_name, schema, accepted, rejected) => {
    for (const instance of accepted) expect(valid(schema, instance), instance).toBe(true);
    for (const instance of rejected) expect(valid(schema, instance), instance).toBe(false);
  });

  it.each(parity.formats)('asserts %s like the gateway', (format, good, bad) => {
    const check = compileSchema({ format });
    expect(check(good)).toBeUndefined();
    expect(check(bad)?.keyword).toBe('format');
  });

  it('fails closed even inside negation', () => {
    expect(() => compileSchema({ not: { format: 'email' } })).toThrow(TypeError);
  });

  it('reports the failing location and keyword', () => {
    const check = compileSchema({ properties: { 'a/b': { items: { type: 'string' } } } });
    expect(check({ 'a/b': ['x', 1] })).toEqual({ path: '/a~1b/1', keyword: 'type' });
  });

  it.each([
    { $schema: 'http://json-schema.org/draft-07/schema#' },
    { $ref: 'https://elsewhere.test/schema' },
    { $ref: '#/$defs/missing' },
    { $ref: '#nowhere' },
    { type: 'float' },
    { pattern: '(' },
    { required: 'a' },
    { minLength: -1 },
    { multipleOf: 0 },
    { properties: { a: 1 } },
  ])('refuses the schema %j instead of guessing', (schema) => {
    expect(() => compileSchema(schema)).toThrow(TypeError);
  });

  it('fails a reference loop that consumes no input', () => {
    expect(() => compileSchema({ $ref: '#' })({})).toThrow(TypeError);
  });
});
