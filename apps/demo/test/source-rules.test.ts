import { existsSync, readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

// Enforces the reference-application rules on everything under src/:
// 1. the gateway is reached only through @moav/client (no direct HTTP, WebSocket, SSE or SignalR usage);
// 2. no fixture identities are hardcoded; everything is discovered from the catalog at runtime;
// 3. components take their colours from the tokens, so both themes stay complete.

const appRoot = fileURLToPath(new URL('../', import.meta.url));
const srcRoot = path.join(appRoot, 'src');
const fixtureCatalog = path.join(appRoot, '../../contracts/fixtures/a-overview/catalog.json');
const syntheticRoot = path.join(appRoot, '../../synthetic');

const FORBIDDEN_ACCESS: readonly { readonly name: string; readonly pattern: RegExp }[] = [
  { name: 'fetch()', pattern: /\bfetch\s*\(/ },
  { name: 'XMLHttpRequest', pattern: /\bXMLHttpRequest\b/ },
  { name: 'EventSource', pattern: /\bEventSource\b/ },
  { name: 'WebSocket', pattern: /\bWebSocket\b/ },
  { name: 'navigator.sendBeacon', pattern: /\bsendBeacon\b/ },
  { name: '@microsoft/signalr', pattern: /@microsoft\/signalr/ },
  { name: 'HTTP client libraries', pattern: /from\s+['"](?:axios|ky|ofetch|undici)['"]/ },
  { name: 'gateway paths', pattern: /['"`/]api\/v1\b|\/hubs\/v1\b/ },
];

/** A literal colour: 3, 4, 6 or 8 hexadecimal digits. */
const HEX_COLOUR = /#(?:[0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})\b/i;

interface Catalog {
  readonly revision: string;
  readonly sources: readonly { providerId: string; revision: string }[];
  readonly entities: readonly { id: string }[];
  readonly reports: readonly { id: string; schemaId: string }[];
  readonly signals: readonly { id: string }[];
  readonly schemas?: readonly { schemaId: string }[];
  readonly operations?: readonly { id: string }[];
}

/** The shared M1 fixture catalog and the catalog of every synthetic source. */
function catalogFiles(): string[] {
  const synthetic = readdirSync(syntheticRoot, { withFileTypes: true })
    .filter((entry) => entry.isDirectory())
    .map((entry) => path.join(syntheticRoot, entry.name, 'catalog.json'))
    .filter((file) => existsSync(file));
  return [fixtureCatalog, ...synthetic];
}

/** Fixture identities named by the task, plus every identity of those catalogs. */
function fixtureIdentities(): string[] {
  const ids = new Set(['demo.uav-a', 'unit-a', 'a.level', 'a.overview', 'demo-a']);
  for (const file of catalogFiles()) {
    const catalog = JSON.parse(readFileSync(file, 'utf8')) as Catalog;
    ids.add(catalog.revision);
    catalog.sources.forEach((s) => ids.add(s.providerId).add(s.revision));
    catalog.entities.forEach((e) => ids.add(e.id));
    catalog.reports.forEach((r) => ids.add(r.id).add(r.schemaId));
    catalog.signals.forEach((s) => ids.add(s.id));
    catalog.schemas?.forEach((s) => ids.add(s.schemaId));
    catalog.operations?.forEach((o) => ids.add(o.id));
  }
  return [...ids];
}

function escape(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** Matches an identity as a whole token: not as part of a longer identifier such as `data.level`. */
function identityPattern(id: string): RegExp {
  return new RegExp(`(?<![A-Za-z0-9_.-])${escape(id)}(?![A-Za-z0-9_])`);
}

function sourceFiles(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const full = path.join(dir, entry.name);
    return entry.isDirectory()
      ? sourceFiles(full)
      : /\.(?:ts|vue|js|mjs|html|css|json)$/.test(entry.name)
        ? [full]
        : [];
  });
}

function violations(text: string): string[] {
  const found = FORBIDDEN_ACCESS.filter((rule) => rule.pattern.test(text)).map((rule) => rule.name);
  for (const id of fixtureIdentities()) {
    if (identityPattern(id).test(text)) {
      found.push(`fixture identity '${id}'`);
    }
  }
  return found;
}

describe('source rules', () => {
  const files = [...sourceFiles(srcRoot), path.join(appRoot, 'index.html')];

  it('scans the application sources', () => {
    expect(files.some((f) => f.endsWith('.vue'))).toBe(true);
    expect(files.some((f) => f.endsWith('.ts'))).toBe(true);
    expect(fixtureIdentities()).toEqual(expect.arrayContaining(['demo.uav-a', 'unit-a', 'unit-a2', 'a.level']));
    // Source B, the station and simulation A.
    expect(fixtureIdentities()).toEqual(
      expect.arrayContaining([
        'demo.uav-b',
        'unit-b',
        'b.inspection',
        'demo.station',
        'desk-1',
        'station.depth',
        'demo-a-sim-r1',
        'a.sim.pause',
      ]),
    );
  });

  it('detects forbidden access and fixture identities', () => {
    expect(violations("const r = await fetch('/x');")).toContain('fetch()');
    expect(violations("import * as signalR from '@microsoft/signalr';")).toContain('@microsoft/signalr');
    expect(violations('new EventSource(url); new WebSocket(url); new XMLHttpRequest();')).toHaveLength(3);
    expect(violations("const id = 'a.level';")).toContain("fixture identity 'a.level'");
    expect(violations('const path = `/api/v1/catalog`;')).toContain('gateway paths');
    expect(violations('const level = data.level; client.getCatalog();')).toEqual([]);
  });

  it('takes every colour of a component from the tokens', () => {
    expect('color: #1a2B3c').toMatch(HEX_COLOUR);
    expect('href="#/live"').not.toMatch(HEX_COLOUR);
    const components = files.filter((f) => f.endsWith('.vue'));
    const literal = components.filter((f) => HEX_COLOUR.test(readFileSync(f, 'utf8')));
    expect(literal.map((f) => path.relative(appRoot, f))).toEqual([]);
  });

  it.each(files.map((f) => [path.relative(appRoot, f), f] as const))(
    '%s uses only @moav/client and hardcodes no fixture identity',
    (_name, file) => {
      expect(violations(readFileSync(file, 'utf8'))).toEqual([]);
    },
  );
});
