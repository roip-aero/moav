// Checks the Compose path from its files alone, without Docker (DEP-01 and ENV-01; operations.md "Development modes").
// Usage: node scripts/compose-check.mjs                 checks deploy/compose.yaml, its Dockerfiles and /.dockerignore
//        node scripts/compose-check.mjs --self-test     proves every rule fails on deploy/check-fixtures/violating
//        node scripts/compose-check.mjs --root <dir>    checks another tree with the same layout
/* global URL */
import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const repoRoot = fileURLToPath(new URL('../', import.meta.url));
const fixtureRoot = path.join(repoRoot, 'deploy/check-fixtures/violating');

const DEFAULT_SERVICES = ['gateway', 'demo'];
const PROFILES = ['bff', 'benchmark'];

/** Paths no build context may contain, and paths the images are built from. */
const FORBIDDEN_IN_CONTEXT = [
  '.git/config',
  '.agents/GOAL.md',
  'src/.agents/notes.md',
  'node_modules/a/index.js',
  'apps/demo/node_modules/a/index.js',
  'packages/client/node_modules/a/index.js',
  'src/Moav.Gateway/bin/Release/a.dll',
  'src/Moav.Gateway/obj/a.json',
  'src/Moav.Gateway/moav-history.sqlite',
  'src/Moav.Gateway/moav-history.sqlite-wal',
  'src/Moav.Gateway/requests.db',
  'src/Moav.Gateway/requests.db-wal',
  'apps/demo/requests.db-shm',
  'apps/demo/.env',
  'apps/demo/.env.local',
];
const REQUIRED_IN_CONTEXT = [
  'package.json',
  'package-lock.json',
  'src/Moav.Gateway/Program.cs',
  'apps/demo/src/main.ts',
];

// ---- A reader for the YAML that compose.yaml uses ----------------------------------------------------------------------

/**
 * Block mappings and sequences, flow sequences of scalars and quoted or plain scalars. Everything else (anchors, merge
 * keys, block scalars, several documents, non-empty flow mappings, tabs, duplicate keys) is refused, so that no setting
 * can hide from the rules in syntax this reader would misread.
 */
function parseYaml(text) {
  const lines = [];
  text.split(/\r?\n/).forEach((raw, index) => {
    if (raw.includes('\t')) fail(index + 1, 'tabs are not supported');
    const content = stripComment(raw).trimEnd();
    if (content.trim() === '') return;
    const indent = content.length - content.trimStart().length;
    lines.push({ number: index + 1, indent, text: content.trim() });
  });
  let position = 0;

  function block(indent) {
    return lines[position].text.startsWith('- ') || lines[position].text === '-' ? sequence(indent) : mapping(indent);
  }

  function sequence(indent) {
    const result = [];
    while (position < lines.length && lines[position].indent === indent && /^-( |$)/.test(lines[position].text)) {
      const line = lines[position];
      const rest = line.text.slice(1).trim();
      if (rest === '') fail(line.number, 'an empty sequence item is not supported');
      if (splitKey(rest)) {
        // "- key: value" starts a mapping whose further keys are indented to the column of the first one.
        lines[position] = { ...line, indent: indent + 2, text: rest };
        result.push(mapping(indent + 2));
      } else {
        position++;
        result.push(scalar(rest, line.number));
      }
    }
    return result;
  }

  function mapping(indent) {
    const result = {};
    while (position < lines.length && lines[position].indent === indent) {
      const line = lines[position];
      if (line.text.startsWith('- ')) break;
      const pair = splitKey(line.text);
      if (!pair) fail(line.number, 'expected "key: value"');
      const [rawKey, value] = pair;
      const key = scalar(rawKey, line.number);
      if (key === '<<') fail(line.number, 'merge keys are not supported');
      if (Object.hasOwn(result, key)) fail(line.number, `duplicate key "${key}"`);
      position++;
      const next = lines[position];
      if (value !== '') {
        result[key] = scalar(value, line.number);
      } else if (next && (next.indent > indent || (next.indent === indent && next.text.startsWith('- ')))) {
        result[key] = block(next.indent);
      } else {
        result[key] = null;
      }
    }
    if (position < lines.length && lines[position].indent > indent) fail(lines[position].number, 'unexpected indent');
    return result;
  }

  if (lines.length === 0) return {};
  const document = block(lines[0].indent);
  if (position < lines.length) fail(lines[position].number, 'unexpected content');
  return document;
}

function fail(line, message) {
  throw new Error(`YAML line ${line}: ${message}.`);
}

function stripComment(line) {
  let quote = '';
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (quote) {
      if (c === quote) quote = '';
    } else if ((c === '"' || c === "'") && (i === 0 || ' [,:-'.includes(line[i - 1]))) {
      quote = c;
    } else if (c === '#' && (i === 0 || line[i - 1] === ' ')) {
      return line.slice(0, i);
    }
  }
  return line;
}

function splitKey(text) {
  const match = /^("[^"]*"|'[^']*'|[^"'[{][^:]*(?::(?! |$)[^:]*)*):(?: (.*))?$/.exec(text);
  return match ? [match[1], (match[2] ?? '').trim()] : undefined;
}

function scalar(text, line) {
  if (text === '{}') return {};
  if (text.startsWith('[')) {
    if (!text.endsWith(']')) fail(line, 'a flow sequence must end on its line');
    const items = text.slice(1, -1).match(/\s*("(?:[^"\\]|\\.)*"|'[^']*'|[^,[\]{}]+)\s*(,|$)/g) ?? [];
    if (items.join('') !== text.slice(1, -1)) fail(line, 'unsupported flow sequence');
    return items.map((item) => scalar(item.replace(/,$/, '').trim(), line));
  }
  if (/^[&*|>{!%@`]/.test(text)) fail(line, `unsupported syntax "${text}"`);
  if (text.startsWith('"')) return JSON.parse(text);
  if (text.startsWith("'")) return text.slice(1, -1).replaceAll("''", "'");
  return text;
}

// ---- Dockerfiles and .dockerignore -------------------------------------------------------------------------------------

function parseDockerfile(text) {
  const stages = [];
  const joined = text.replace(/\\\r?\n/g, ' ');
  for (const line of joined.split(/\r?\n/)) {
    const match = /^\s*([A-Za-z]+)\s+(.*?)\s*$/.exec(line);
    if (!match || line.trim().startsWith('#')) continue;
    const instruction = match[1].toUpperCase();
    const rest = match[2];
    if (instruction === 'FROM') {
      const [image, , name] = rest.split(/\s+/).filter((word) => !word.startsWith('--'));
      stages.push({ image, name, instructions: [] });
    } else {
      stages.at(-1)?.instructions.push([instruction, rest]);
    }
  }
  return stages;
}

/** The USER the image of `target` (default: the last stage) runs as, following FROM to earlier stages. */
function userOf(stages, target) {
  let stage = target ? stages.find((s) => s.name === target) : stages.at(-1);
  while (stage) {
    const user = stage.instructions.findLast(([instruction]) => instruction === 'USER');
    if (user) return user[1];
    const from = stage.image;
    stage = stages.slice(0, stages.indexOf(stage)).find((s) => s.name === from);
  }
  return undefined;
}

const isRoot = (user) => /^(root|0)(:.*)?$/.test(user);

/** Whether Docker leaves `file` out of the build context: the last pattern matching it or a parent directory wins. */
function isIgnored(dockerignore, file) {
  const parts = file.split('/');
  const candidates = parts.map((_, i) => parts.slice(0, i + 1).join('/'));
  let ignored = false;
  for (const raw of dockerignore.split(/\r?\n/)) {
    let pattern = raw.trim();
    if (!pattern || pattern.startsWith('#')) continue;
    const negated = pattern.startsWith('!');
    if (negated) pattern = pattern.slice(1);
    pattern = pattern.replace(/^\//, '').replace(/\/$/, '');
    const source = pattern
      .split(/(\*\*\/|\*\*|\*|\?)/)
      .map((token) => {
        if (token === '**/') return '(?:.*/)?';
        if (token === '**') return '.*';
        if (token === '*') return '[^/]*';
        if (token === '?') return '[^/]';
        return token.replace(/[.+^${}()|[\]\\]/g, '\\$&');
      })
      .join('');
    const expression = new RegExp(`^${source}$`);
    if (candidates.some((candidate) => expression.test(candidate))) ignored = !negated;
  }
  return ignored;
}

// ---- Rules -------------------------------------------------------------------------------------------------------------

function environmentOf(service) {
  const environment = service.environment ?? {};
  if (!Array.isArray(environment)) return environment;
  return Object.fromEntries(
    environment.map((entry) => {
      const separator = entry.indexOf('=');
      return separator < 0 ? [entry, ''] : [entry.slice(0, separator), entry.slice(separator + 1)];
    }),
  );
}

/** Named volume mounts of a service as [volume, directory] pairs. */
function mountsOf(service) {
  return (service.volumes ?? []).map((volume) => {
    if (typeof volume !== 'string') return [volume.type === 'volume' ? volume.source : undefined, volume.target];
    const [source, target] = volume.split(':');
    return [/^[A-Za-z0-9][A-Za-z0-9_.-]*$/.test(source) ? source : undefined, target];
  });
}

const bindsLoopback = (port) =>
  typeof port === 'string' ? port.startsWith('127.0.0.1:') : port?.host_ip === '127.0.0.1';

const networksOf = (service) =>
  Array.isArray(service.networks) ? service.networks : Object.keys(service.networks ?? {});

/** Every violation in the tree at `root`, each as `{ rule, message }`. */
function check(root) {
  const violations = [];
  const report = (rule, message) => violations.push({ rule, message });
  const read = (file) => (existsSync(path.join(root, file)) ? readFileSync(path.join(root, file), 'utf8') : undefined);

  const composeText = read('deploy/compose.yaml');
  if (composeText === undefined) return [{ rule: 'compose-file', message: 'deploy/compose.yaml is missing.' }];
  const compose = parseYaml(composeText);
  const services = compose.services ?? {};
  const entries = Object.entries(services);

  // Default services and profiles.
  const defaults = entries.filter(([, s]) => !s.profiles?.length).map(([name]) => name);
  if ([...defaults].sort().join() !== [...DEFAULT_SERVICES].sort().join()) {
    report('default-services', `Without a profile exactly gateway and demo start, not: ${defaults.join(', ')}.`);
  }
  const used = new Set(entries.flatMap(([, s]) => s.profiles ?? []));
  for (const profile of PROFILES) {
    if (!used.has(profile)) report('profiles', `Profile "${profile}" has no service.`);
  }
  for (const profile of used) {
    if (!PROFILES.includes(profile)) report('profiles', `Unexpected profile "${profile}".`);
  }

  const owners = new Map();
  for (const [name, service] of entries) {
    const environment = environmentOf(service);
    const build = typeof service.build === 'string' ? { context: service.build } : service.build;

    // Only images built here: no collector, broker or database service.
    if (!build)
      report('external-service', `${name} runs a third-party image; every service is built from this repository.`);

    for (const port of service.ports ?? []) {
      if (!bindsLoopback(port)) report('loopback', `${name} publishes ${JSON.stringify(port)} beyond 127.0.0.1.`);
    }
    if (service.network_mode !== undefined) report('internal-network', `${name} sets network_mode.`);
    if (service.privileged !== undefined && service.privileged !== 'false')
      report('non-root', `${name} is privileged.`);
    if (service.user !== undefined && isRoot(service.user)) report('non-root', `${name} runs as ${service.user}.`);

    let target;
    if (build) {
      const context = path.posix.join('deploy', build.context ?? '.');
      const file = path.posix.join(context, build.dockerfile ?? 'Dockerfile');
      const text = read(file);
      target = build.target;
      if (text === undefined) {
        report('dockerfile', `${name}: ${file} is missing.`);
      } else {
        const stages = parseDockerfile(text);
        const user = userOf(stages, target);
        if (user === undefined || isRoot(user)) report('non-root', `${name}: ${file} sets no non-root USER.`);
        for (const { instructions } of stages) {
          for (const [instruction, rest] of instructions) {
            if (instruction === 'RUN' && /\bnpm\s+(install|i)\b/.test(rest)) {
              report('locked-npm', `${file} installs without the lockfile: ${rest}`);
            }
          }
          if (
            instructions.some(([i, rest]) => i === 'RUN' && /\bnpm\s+ci\b/.test(rest)) &&
            !instructions.some(([i, rest]) => i === 'COPY' && rest.includes('package-lock.json'))
          ) {
            report('locked-npm', `${file} runs npm ci without copying package-lock.json.`);
          }
        }
      }
    }

    const probe = [service.healthcheck?.test].flat().join(' ');
    if (!/\/health\/(live|ready)\b/.test(probe) || service.healthcheck?.disable === 'true') {
      report('healthcheck', `${name} has no health check on /health/live or /health/ready.`);
    }

    // The .NET hosts name the hosts they answer to.
    if (name !== 'demo') {
      const hosts = environment.AllowedHosts;
      if (!hosts || /[*$]/.test(hosts)) report('allowed-hosts', `${name} must set AllowedHosts without a wildcard.`);
    }

    if (name === 'gateway' || target === 'gateway') {
      const origins = Object.entries(environment).filter(([key]) => /^Gateway__AllowedOrigins__\d+$/.test(key));
      // A port may be interpolated; the scheme and the host may not.
      const explicit = /^https?:\/\/[A-Za-z0-9.-]+(:(\d+|\$\{[A-Z_]+:-\d+\}))?$/;
      if (origins.length === 0 || origins.some(([, value]) => !explicit.test(value))) {
        report('origins', `${name} must list its browser origins explicitly in Gateway__AllowedOrigins__N.`);
      }

      if (environment.History__Enabled !== 'true') report('volumes', `${name} does not record history.`);
      const mounts = mountsOf(service);
      const volumeOf = (key) => {
        const file = environment[key];
        const directory = file ? path.posix.dirname(file) : undefined;
        const volume = mounts.find(([source, mounted]) => source && mounted === directory)?.[0];
        if (!volume || !Object.hasOwn(compose.volumes ?? {}, volume)) {
          report('volumes', `${name}: ${key} must lie directly in a declared named volume (its WAL files go with it).`);
          return undefined;
        }
        return volume;
      };
      const history = volumeOf('History__Path');
      const requests = volumeOf('Requests__Path');
      if (history && history === requests) report('volumes', `${name} keeps history and requests in one volume.`);
    }

    for (const [volume] of mountsOf(service)) {
      if (!volume) continue;
      if (owners.has(volume)) report('volumes', `${name} shares volume ${volume} with ${owners.get(volume)}.`);
      owners.set(volume, name);
    }
  }

  // Services meet only on internal networks, and all of them on one.
  const internal = Object.entries(compose.networks ?? {})
    .filter(([, network]) => network?.internal === 'true')
    .map(([name]) => name);
  if (!internal.some((network) => entries.every(([, s]) => networksOf(s).includes(network)))) {
    report('internal-network', 'No internal network joins all services.');
  }
  entries.forEach(([name, service], i) => {
    for (const [other, peer] of entries.slice(i + 1)) {
      const open = networksOf(service).filter((n) => networksOf(peer).includes(n) && !internal.includes(n));
      if (open.length) report('internal-network', `${name} and ${other} share the non-internal ${open.join(', ')}.`);
    }
  });

  // The web server proxies under another Host, so it must refuse unknown ones itself.
  const nginx = read('deploy/nginx/default.conf') ?? '';
  if (!/listen\s+8080\s+default_server;\s*return\s+421;/.test(nginx)) {
    report('web-hosts', 'deploy/nginx/default.conf must answer 421 to unknown host names.');
  }

  const dockerignore = read('.dockerignore');
  if (dockerignore === undefined) {
    report('context', '.dockerignore is missing.');
  } else {
    for (const file of FORBIDDEN_IN_CONTEXT) {
      if (!isIgnored(dockerignore, file)) report('context', `.dockerignore lets ${file} into the build context.`);
    }
    for (const file of REQUIRED_IN_CONTEXT) {
      if (isIgnored(dockerignore, file)) report('context', `.dockerignore leaves out ${file}.`);
    }
  }
  return violations;
}

// ---- Command line ------------------------------------------------------------------------------------------------------

const ALL_RULES = [
  'default-services',
  'profiles',
  'external-service',
  'loopback',
  'internal-network',
  'non-root',
  'healthcheck',
  'allowed-hosts',
  'origins',
  'volumes',
  'locked-npm',
  'web-hosts',
  'context',
];

function selfTest() {
  const problems = [];
  const found = check(fixtureRoot);
  for (const rule of ALL_RULES) {
    if (!found.some((violation) => violation.rule === rule))
      problems.push(`rule "${rule}" passed the violating fixture`);
  }
  for (const { rule, message } of check(repoRoot)) problems.push(`the repository violates ${rule}: ${message}`);
  for (const refused of ['a: &x 1', 'a: *x', 'a:\n  <<: b', 'a: |\n  b', 'a: 1\na: 2', 'a: {b: 1}', '---\na: 1']) {
    try {
      parseYaml(refused);
      problems.push(`the YAML reader accepted ${JSON.stringify(refused)}`);
    } catch {
      // Refused, as it must be.
    }
  }
  if (problems.length) {
    console.error(`compose-check self-test FAILED:\n- ${problems.join('\n- ')}`);
    return 1;
  }
  console.log(`compose-check self-test passed: the violating fixture fails all ${ALL_RULES.length} rules.`);
  return 0;
}

function main() {
  const { values } = parseArgs({ options: { 'self-test': { type: 'boolean' }, root: { type: 'string' } } });
  if (values['self-test']) return selfTest();
  const violations = check(values.root ? path.resolve(values.root) : repoRoot);
  for (const { rule, message } of violations) console.error(`${rule}: ${message}`);
  console.log(violations.length ? `compose-check FAILED: ${violations.length} violations.` : 'compose-check passed.');
  return violations.length ? 1 : 0;
}

process.exitCode = main();
