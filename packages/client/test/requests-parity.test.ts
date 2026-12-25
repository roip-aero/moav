import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, it, vi } from 'vitest';
import { CommunicationClient } from '../src/index.js';
import type { RequestDetail, RequestStatus, SubmitRequest } from '../src/requests.js';
import { repoRoot, startGateway } from './helpers/gateway.js';

// The C# twin is tests/Moav.Client.Tests/Requests/Parity/RequestParityTests.cs; both run these cases.
interface Scenario {
  readonly submission: SubmitRequest;
  readonly status: RequestStatus;
  readonly stage?: string;
  readonly error?: string;
  readonly result?: unknown;
  readonly replayInput?: unknown;
}

const scenarios = JSON.parse(readFileSync(join(repoRoot, 'scripts/requests/parity.json'), 'utf8')) as Scenario[];

function scenario(key: string): Scenario {
  const found = scenarios.find((s) => s.submission.idempotencyKey === key);
  if (!found) throw new Error(`Missing parity case ${key}`);
  return found;
}

function check(expected: Scenario, detail: RequestDetail): void {
  expect(detail.status).toBe(expected.status);
  expect(detail.outcome).toBeDefined();
  if (expected.error !== undefined) {
    expect(detail.outcome?.error?.code).toBe(expected.error);
    expect(detail.outcome?.effectUncertain).toBe(true);
  }
  if (expected.result !== undefined) expect(detail.outcome?.result).toEqual(expected.result);
}

it.skipIf(process.env['MOAV_SKIP_INTEGRATION'] === '1')(
  'reaches the shared request outcomes across independent clients',
  async () => {
    const gateway = await startGateway(90_000, true);
    const clients: CommunicationClient[] = [];
    const create = () => {
      const client = new CommunicationClient({
        baseUrl: gateway.baseUrl,
        requestTimeoutMs: 120_000,
        connectTimeoutMs: 120_000,
      });
      clients.push(client);
      return client;
    };
    // Longer than the C# twin's 90 s guard: a slow machine must not end a wait early.
    const wait = { timeout: 90_000 };
    try {
      const observer = create();
      await observer.connect();
      const cancel = scenario('cancel');
      const changes: RequestDetail[] = [];
      const watch = await observer.watchRequests({ correlationIds: ['cancel'] }, (d) => {
        changes.push(d);
      });

      const owner = create();
      await owner.connect();
      const owned = await owner.submit(cancel.submission);
      const id = owned.requestId;
      owned.dispose();
      await owner.dispose();

      // An equivalent submission (reordered input) from another client replays the same durable request.
      const replay = await observer.submit({ ...cancel.submission, input: cancel.replayInput });
      expect(replay.accepted.replayed).toBe(true);
      expect(replay.requestId).toBe(id);

      const invalid = scenario('invalid');
      const failed = await observer.execute(invalid.submission);
      check(invalid, failed);

      await vi.waitFor(
        () => expect(changes.some((d) => d.status === 'running' && d.progress?.stage === cancel.stage)).toBe(true),
        wait,
      );
      await replay.cancel();
      check(cancel, await replay.wait());
      await vi.waitFor(() => expect(changes.at(-1)?.status).toBe(cancel.status), wait);
      expect(changes.every((d) => d.requestId === id)).toBe(true);
      await watch.dispose();
      expect(observer.activeSubscriptionCount).toBe(0);

      const timeout = scenario('timeout');
      const timedOut = await observer.execute(timeout.submission);
      check(timeout, timedOut);

      // No hub connection for this client. Completion is established before anything waits for it.
      const offline = create();
      const missed = scenario('missed');
      const pending = await offline.submit(missed.submission);
      await vi.waitFor(async () => expect((await observer.getRequest(pending.requestId)).outcome).toBeDefined(), wait);
      const authoritative = await observer.getRequest(pending.requestId);
      const recovered = await pending.wait();
      check(missed, recovered);
      expect(recovered.revision).toBe(authoritative.revision);
      expect(recovered.outcome?.result).toEqual(authoritative.outcome?.result);

      // A handle obtained after completion receives no notification and reconciles from REST.
      const after = await observer.submit(missed.submission);
      expect(after.accepted.replayed).toBe(true);
      const caughtUp = await after.wait();
      check(missed, caughtUp);
      expect(caughtUp.revision).toBe(authoritative.revision);

      // The TypeScript watch also reconciles on registration. The C# watch only carries hints (read REST).
      const reconciled: RequestDetail[] = [];
      const late = await observer.watchRequests({ requestIds: [pending.requestId] }, (d) => {
        reconciled.push(d);
      });
      await vi.waitFor(() => expect(reconciled.map((d) => d.revision)).toEqual([authoritative.revision]), wait);
      await late.dispose();
      expect(observer.activeSubscriptionCount).toBe(0);

      const invocations = gateway.invocations();
      for (const requestId of [id, failed.requestId, timedOut.requestId, pending.requestId])
        expect(invocations.filter((i) => i === requestId)).toHaveLength(1);
    } finally {
      await Promise.all(clients.map((c) => c.dispose()));
      await gateway.stop();
    }
  },
  180_000,
);
