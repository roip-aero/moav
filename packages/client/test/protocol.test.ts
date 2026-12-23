// Runtime contract validation and lossless number handling (review blocker 5).
import { MessageType, NullLogger } from '@microsoft/signalr';
import type { InvocationMessage } from '@microsoft/signalr';
import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  isInt64String,
  isLosslessNumber,
  isWireTimestamp,
  LosslessJsonHubProtocol,
  LosslessNumber,
  MoavProtocolError,
  parseJson,
  validateSignalBatch,
  validateSignalObservation,
  validateSubscriptionAck,
} from '../src/index.js';
import type { CommunicationClientOptions, SignalBatch, SignalObservation } from '../src/index.js';
import {
  ack,
  batch,
  byPath,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  observation,
  systemInfo,
  tick,
} from './helpers/fakes.js';
import type { FakeHub } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

function client(fake: FakeFetch, options: Partial<CommunicationClientOptions> = {}): CommunicationClient {
  const created = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch, ...options });
  clients.push(created);
  return created;
}

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

/**
 * Tokens a double cannot carry: integers beyond 2^53 in any spelling (including ones whose shortest double spelling is
 * the same text, like 1000000000000000100, and exactly representable ones like 1e19), and decimals with more digits
 * than a double keeps.
 */
const EXACT = [
  '9007199254740993',
  '-9007199254740993',
  '-9223372036854775808',
  '18446744073709551615',
  '1000000000000000100',
  '1e19',
  '9007199254740992',
  '123456789012345678.5',
  '0.10000000000000000555',
];

/** Tokens that stay plain numbers: safe integers in any spelling and decimals that round-trip. */
const SAFE: [string, number][] = [
  ['9007199254740991', 9007199254740991],
  ['-9007199254740991', -9007199254740991],
  ['9.007199254740991e15', 9007199254740991],
  ['1e15', 1e15],
  ['2.5e3', 2500],
  ['1.0', 1],
  ['0.1', 0.1],
  ['-17.25', -17.25],
  ['1.5e-7', 1.5e-7],
  ['123456789.123456', 123456789.123456],
];

interface ObservationJsonOptions {
  readonly sequence?: string;
  readonly session?: string;
  readonly key?: { providerId: string; entityId: string; signalId: string };
}

function observationJson(valueText: string, options: ObservationJsonOptions = {}): string {
  const {
    sequence = '9007199254740993',
    session = 'gw',
    key = { providerId: 'p.x', entityId: 'e-1', signalId: 's.y' },
  } = options;
  return (
    `{"providerId":"${key.providerId}","entityId":"${key.entityId}","signalId":"${key.signalId}","reportId":"r.z",` +
    `"observationRef":"ref-1","catalogRevision":"rev","gatewaySessionId":"${session}","ingestionSequence":"${sequence}",` +
    `"sourceTimestamp":"2026-01-01T10:00:00.1234567Z","receivedTimestamp":"2026-01-01T10:00:00.2000000Z",` +
    `"effectiveTimestamp":"2026-01-01T10:00:00.1234567Z","value":${valueText},"availability":"present",` +
    `"validity":"valid","flags":[]}`
  );
}

describe('lossless JSON parser', () => {
  it.each(EXACT)('keeps %s exactly as a LosslessNumber', (text) => {
    const parsed = parseJson(`{"value":${text},"nested":[${text}]}`) as { value: unknown; nested: unknown[] };
    expect(isLosslessNumber(parsed.value)).toBe(true);
    expect((parsed.value as LosslessNumber).value).toBe(text);
    expect(String(parsed.nested[0])).toBe(text);
    expect(String(JSON.stringify(parsed.value))).toBe(JSON.stringify(text));
  });

  it('keeps 1000000000000000100 although its shortest double spelling is the same text', () => {
    // The double nearest to it is 1000000000000000128: comparing spellings alone would silently accept it.
    expect(String(JSON.parse('1000000000000000100'))).toBe('1000000000000000100');
    expect(BigInt(JSON.parse('1000000000000000100') as number)).toBe(1000000000000000128n);
    const parsed = parseJson('1000000000000000100') as LosslessNumber;
    expect(isLosslessNumber(parsed)).toBe(true);
    expect(parsed.toBigInt()).toBe(1000000000000000100n);
  });

  it('expands exponent-form integers exactly', () => {
    const parsed = parseJson('[1e19, -1.5e20, 12.5e1]') as unknown[];
    expect((parsed[0] as LosslessNumber).toBigInt()).toBe(10000000000000000000n);
    expect((parsed[1] as LosslessNumber).toBigInt()).toBe(-150000000000000000000n);
    expect((parsed[0] as LosslessNumber).isInteger).toBe(true);
    expect(parsed[2]).toBe(125);
    expect(() => (parseJson('123456789012345678.5') as LosslessNumber).toBigInt()).toThrow(RangeError);
  });

  it.each(SAFE)('keeps %s as the plain number %d', (text, expected) => {
    const parsed = parseJson(`[${text}]`) as unknown[];
    expect(parsed[0]).toBe(expected);
  });

  it('keeps numbers that round-trip as plain numbers', () => {
    expect(
      parseJson('[0, -0, 1.0, 0.1, 1e5, 1.5E-7, 42, -17.25, 9007199254740991, -9007199254740991, 123456789012]'),
    ).toEqual([0, -0, 1, 0.1, 100000, 1.5e-7, 42, -17.25, 9007199254740991, -9007199254740991, 123456789012]);
  });

  it('parses strings, escapes, literals and nesting like JSON.parse', () => {
    const text = '{"a":"x\\"y\\\\z\\/\\n\\u00e9\\ud83d\\ude00","b":[true,false,null,{}],"c":{"d":[]},"__proto__":1}';
    const parsed = parseJson(text) as Record<string, unknown>;
    expect(parsed).toEqual(JSON.parse(text));
    expect(Object.getPrototypeOf(parsed)).toBe(Object.prototype);
    expect(Object.prototype.hasOwnProperty.call(parsed, '__proto__')).toBe(true);
  });

  it.each(['', '{', '[1,]', '{"a":1,}', '01', '1.', '-', 'tru', '"\\x"', '"a', '{"a" 1}', '[1] 2', 'NaN'])(
    'rejects malformed JSON %j',
    (text) => {
      expect(() => parseJson(text)).toThrow(SyntaxError);
    },
  );

  it('offers exact conversions on LosslessNumber', () => {
    const big = new LosslessNumber('18446744073709551615');
    expect(big.isInteger).toBe(true);
    expect(big.toBigInt()).toBe(18446744073709551615n);
    expect(JSON.stringify({ v: big })).toBe('{"v":"18446744073709551615"}');
    expect(() => new LosslessNumber('0.10000000000000000555').toBigInt()).toThrow(RangeError);
    expect(() => new LosslessNumber('abc')).toThrow(SyntaxError);
  });
});

describe('precision through the REST transport', () => {
  it.each(EXACT)('delivers %s inside a current-state value unchanged', async (text) => {
    const body =
      `{"gatewaySessionId":"gw","catalogRevision":"rev","items":[{"providerId":"p.x","entityId":"e-1",` +
      `"signalId":"s.y","latest":${observationJson(text)},"freshness":"fresh",` +
      `"evaluatedAt":"2026-01-01T10:00:01.0000000Z"}]}`;
    // No catalog (404): the value is validated structurally only and counted.
    const fake = new FakeFetch().respond(
      byPath({
        'current/signals/query': () =>
          new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } }),
      }),
    );
    const c = client(fake);
    const result = await c.queryCurrentSignals([{ providerId: 'p.x', entityId: 'e-1', signalId: 's.y' }]);
    const latest = result.items[0]?.latest as SignalObservation;
    expect(isLosslessNumber(latest.value)).toBe(true);
    expect(String(latest.value)).toBe(text);
    expect(latest.ingestionSequence).toBe('9007199254740993');
    expect(c.unverifiedObservations).toBe(1);
  });

  it.each(SAFE)('delivers %s inside a current-state value as a plain number', async (text, expected) => {
    const body =
      `{"gatewaySessionId":"gw","catalogRevision":"rev","items":[{"providerId":"p.x","entityId":"e-1",` +
      `"signalId":"s.y","latest":${observationJson(text)},"freshness":"fresh",` +
      `"evaluatedAt":"2026-01-01T10:00:01.0000000Z"}]}`;
    const fake = new FakeFetch().respond(
      byPath({
        'current/signals/query': () =>
          new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } }),
      }),
    );
    const result = await client(fake).queryCurrentSignals([{ providerId: 'p.x', entityId: 'e-1', signalId: 's.y' }]);
    expect(result.items[0]?.latest?.value).toBe(expected);
  });
});

describe('precision through the hub protocol', () => {
  it.each(EXACT)('parses %s in a SignalBatch frame without rounding and the client accepts it', async (text) => {
    const frame =
      `{"type":1,"target":"SignalBatch","arguments":[{"gatewaySessionId":"session-1","generation":"1",` +
      `"subscriptionId":"sub-1","subscriptionRevision":1,"batchSequence":"9223372036854775807",` +
      `"observations":[${observationJson(text, { session: 'session-1', key: KEY })}]}]}\u001e{"type":6}\u001e`;
    const messages = new LosslessJsonHubProtocol().parseMessages(frame, NullLogger.instance);
    expect(messages.map((m) => m.type)).toEqual([MessageType.Invocation, MessageType.Ping]);
    const payload = (messages[0] as InvocationMessage).arguments[0] as SignalBatch;
    const value = payload.observations[0]?.value;
    expect(isLosslessNumber(value)).toBe(true);
    expect(String(value)).toBe(text);
    expect(validateSignalBatch(payload)).toBe(payload);

    // End to end through the client's routing: the exact value reaches the consumer.
    const { factory, hubs } = hubFactory((hub) => {
      hub.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe'
          ? Promise.resolve(true)
          : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    });
    const c = client(new FakeFetch().respond(byPath({ 'system/info': json(systemInfo()) })), {
      hubConnectionFactory: factory,
    });
    await c.connect();
    const handle = await c.subscribeSignals({ streams: [KEY], subscriptionId: 'sub-1', includeSnapshot: false });
    (hubs[0] as FakeHub).emit('SignalBatch', {
      ...payload,
      subscriptionId: hubs[0]?.wireId(0),
    });
    const received: SignalBatch[] = [];
    for await (const b of handle) {
      received.push(b);
      break;
    }
    expect(String(received[0]?.observations[0]?.value)).toBe(text);
    expect(handle.unverifiedObservations).toBe(1);
  });

  it.each(SAFE)('parses %s in a SignalBatch frame as a plain number', (text, expected) => {
    const frame =
      `{"type":1,"target":"SignalBatch","arguments":[{"gatewaySessionId":"session-1","generation":"1",` +
      `"subscriptionId":"sub-1","subscriptionRevision":1,"batchSequence":"1",` +
      `"observations":[${observationJson(text, { session: 'session-1', key: KEY })}]}]}\u001e`;
    const [message] = new LosslessJsonHubProtocol().parseMessages(frame, NullLogger.instance);
    const payload = (message as InvocationMessage).arguments[0] as SignalBatch;
    expect(payload.observations[0]?.value).toBe(expected);
  });

  it('rejects incomplete frames and frames without a numeric type', () => {
    const protocol = new LosslessJsonHubProtocol();
    expect(() => protocol.parseMessages('{"type":6}', NullLogger.instance)).toThrow('incomplete');
    expect(() => protocol.parseMessages('{"target":"x"}\u001e', NullLogger.instance)).toThrow('Invalid payload');
    expect(protocol.parseMessages('{"type":99}\u001e', NullLogger.instance)).toEqual([]);
  });
});

describe('contract validation', () => {
  const valid = observation(1, 5);

  it.each<[string, Record<string, unknown>]>([
    ['numeric ingestionSequence', { ingestionSequence: 9 }],
    ['non-decimal ingestionSequence', { ingestionSequence: '1e3' }],
    ['malformed timestamp', { receivedTimestamp: '2026-01-01 10:00:00' }],
    ['unknown availability', { availability: 'maybe' }],
    ['unknown validity', { validity: 'sortOf' }],
    ['unknown flag', { flags: ['weird'] }],
    ['non-array flags', { flags: 'duplicate' }],
    ['present without value', { value: undefined }],
    ['present with null', { value: null }],
    ['null with a value', { availability: 'null' }],
    ['absent with a value', { availability: 'absent' }],
    ['missing signalId', { signalId: undefined }],
  ])('rejects an observation with %s', (_name, patch) => {
    const broken = Object.fromEntries(
      Object.entries({ ...valid, ...patch }).filter(([key, value]) => !(key in patch && value === undefined)),
    );
    expect(() => validateSignalObservation(broken)).toThrow(MoavProtocolError);
  });

  it('accepts explicit null and absent observations', () => {
    const { value: _omit, ...absent } = { ...valid, availability: 'absent' as const };
    expect(_omit).toBe(5);
    expect(validateSignalObservation(absent)).toBe(absent);
    const explicitNull = { ...valid, availability: 'null' as const, value: null };
    expect(validateSignalObservation(explicitNull)).toBe(explicitNull);
  });

  it('reports the JSON path and context', () => {
    const error = (() => {
      try {
        validateSignalBatch({ ...batch('s', 1, 1), batchSequence: 2 });
      } catch (e) {
        return e as MoavProtocolError;
      }
      return undefined;
    })();
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect(error?.path).toBe('$.batchSequence');
    expect(error?.context).toBe('SignalBatch');
  });

  it('validates acknowledgements', () => {
    expect(() => validateSubscriptionAck({ ...ack('x'), generation: 1 })).toThrow(MoavProtocolError);
    expect(() =>
      validateSubscriptionAck({ ...ack('x'), effective: { delivery: 'sometimes', qualityPolicy: 'allObservations' } }),
    ).toThrow(MoavProtocolError);
    expect(validateSubscriptionAck(ack('x', false)).rejections).toHaveLength(1);
  });

  it('rejects malformed REST bodies with MoavProtocolError and does not retry', async () => {
    const info = { ...systemInfo(), limits: { ...systemInfo().limits, maxBatchItems: '500' } };
    const fake = new FakeFetch().respond(json(info));
    const error = (await client(fake)
      .getSystemInfo()
      .catch((e: unknown) => e)) as MoavProtocolError;
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect(error.path).toBe('$.limits.maxBatchItems');
    expect(fake.requests).toHaveLength(1);
  });

  it('rejects invalid JSON bodies with MoavProtocolError', async () => {
    const fake = new FakeFetch().respond(() => new Response('{"apiVersion":', { status: 200 }));
    await expect(client(fake).getSystemInfo()).rejects.toBeInstanceOf(MoavProtocolError);
  });

  it('rejects a page whose hasMore lacks a cursor and a catalog with an unknown value type', async () => {
    const fake = new FakeFetch().respond(
      json({ items: [], hasMore: true, revision: 'r' }),
      json({
        apiVersion: '1.0',
        revision: 'r',
        adapterInstanceId: 'a',
        sources: [],
        entities: [],
        reports: [],
        signals: [
          {
            providerId: 'p.x',
            id: 's.y',
            reportId: 'r.z',
            valuePath: '/v',
            valueType: 'complex128',
            displayName: 'S',
            categoryPath: [],
            tags: [],
          },
        ],
      }),
    );
    const c = client(fake);
    await expect(c.getSignals()).rejects.toMatchObject({ path: '$.nextCursor' });
    await expect(c.getCatalog()).rejects.toMatchObject({ path: '$.signals[0].valueType' });
  });

  it('faults and releases a subscription that receives a malformed hub envelope', async () => {
    const { factory, hubs } = hubFactory((hub) => {
      hub.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe'
          ? Promise.resolve(true)
          : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    });
    const c = client(new FakeFetch().respond(json(systemInfo())), { hubConnectionFactory: factory });
    await c.connect();
    const handle = await c.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const errors: Error[] = [];
    handle.onError((e) => errors.push(e));
    const hub = hubs[0] as FakeHub;
    const bad = batch(handle.subscriptionId, 1, 1);
    hub.emit('SignalBatch', { ...bad, observations: [{ ...bad.observations[0], availability: 'absent' }] });
    expect(handle.state).toBe('faulted');
    expect(errors[0]).toBeInstanceOf(MoavProtocolError);
    await expect(handle.closed).resolves.toMatchObject({ state: 'faulted' });
    await tick();
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0])).toEqual([
      handle.subscriptionId,
    ]);
    expect(c.activeSubscriptionCount).toBe(0);
  });

  it('rejects a malformed invocation result with MoavProtocolError and releases an apparent acceptance', async () => {
    let id = '';
    const { factory, hubs } = hubFactory((hub) => {
      hub.onInvoke = (_h, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        id = (args[0] as { subscriptionId: string }).subscriptionId;
        return Promise.resolve({ ...ack(id), revision: 'one' });
      };
    });
    const c = client(new FakeFetch().respond(json(systemInfo())), { hubConnectionFactory: factory });
    await c.connect();
    await expect(c.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect((hubs[0] as FakeHub).invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0])).toEqual([
      id,
    ]);
  });
});

describe('representation bounds (round 2)', () => {
  it.each(['0', '-1', '1', '9223372036854775807', '-9223372036854775808', '1000000000000000000'])(
    'accepts the int64 %s',
    (text) => {
      expect(isInt64String(text)).toBe(true);
      const validated = validateSignalObservation({ ...observation(1, 5), ingestionSequence: text });
      expect(validated.ingestionSequence).toBe(text);
    },
  );

  it.each([
    '9223372036854775808',
    '-9223372036854775809',
    '18446744073709551615',
    '99999999999999999999',
    '00',
    '01',
    '-0',
    '+1',
    '1.0',
    '1e3',
    ' 1',
    '',
  ])('rejects the int64 %j', (text) => {
    expect(isInt64String(text)).toBe(false);
    expect(() => validateSignalObservation({ ...observation(1, 5), ingestionSequence: text })).toThrow(
      MoavProtocolError,
    );
  });

  it.each([
    '2026-01-01T00:00:00Z',
    '2026-01-01T10:00:00.0000000Z',
    '2024-02-29T23:59:59.9999999Z',
    '2000-02-29T12:00:00Z',
    '2026-12-31T23:59:59.1Z',
    '2026-04-30T00:00:00Z',
    '2026-06-30T12:00:00+14:00',
    '2026-06-30T12:00:00-12:30',
    '0001-01-01T00:00:00Z',
    '9999-12-31T23:59:59.9999999Z',
  ])('accepts the timestamp %s unchanged', (text) => {
    expect(isWireTimestamp(text)).toBe(true);
    const validated = validateSignalObservation({ ...observation(1, 5), receivedTimestamp: text });
    expect(validated.receivedTimestamp).toBe(text);
    expect(typeof validated.receivedTimestamp).toBe('string');
  });

  it.each([
    '2026-02-30T25:61:00Z',
    '2026-02-30T00:00:00Z',
    '2025-02-29T00:00:00Z',
    '1900-02-29T00:00:00Z',
    '2026-04-31T00:00:00Z',
    '2026-13-01T00:00:00Z',
    '2026-00-10T00:00:00Z',
    '2026-01-00T00:00:00Z',
    '2026-01-01T24:00:00Z',
    '2026-01-01T23:60:00Z',
    '2026-01-01T23:59:60Z',
    '2026-01-01T00:00:00.12345678Z',
    '2026-01-01T00:00:00.Z',
    '2026-01-01T00:00:00',
    '2026-01-01T00:00:00+15:00',
    '2026-01-01T00:00:00+14:30',
    '2026-01-01T00:00:00+01:60',
    '2026-01-01T00:00:00+0100',
    '0000-01-01T00:00:00Z',
    '2026-01-01t00:00:00z',
    '2026-01-01 00:00:00Z',
    '26-01-01T00:00:00Z',
  ])('rejects the timestamp %j', (text) => {
    expect(isWireTimestamp(text)).toBe(false);
    expect(() => validateSignalObservation({ ...observation(1, 5), effectiveTimestamp: text })).toThrow(
      MoavProtocolError,
    );
  });

  it('applies the bounds to envelope sequences', () => {
    expect(() => validateSignalBatch({ ...batch('s', 1, 1), batchSequence: '9223372036854775808' })).toThrow(
      MoavProtocolError,
    );
    expect(() => validateSubscriptionAck({ ...ack('x'), generation: '-9223372036854775809' })).toThrow(
      MoavProtocolError,
    );
    expect(validateSignalBatch({ ...batch('s', 1, 1), batchSequence: '9223372036854775807' }).batchSequence).toBe(
      '9223372036854775807',
    );
  });
});
