// Usage: node dist/src/main.js <gateway-url> [--operation-capability <name>] [--operation-input <json>]
//                              [--timeout-seconds <n>]
import { parseArgs } from 'node:util';
import { CommunicationClient } from '@moav/client';
import { walkthrough } from './walkthrough.js';

// stdout carries only the JSON result; progress goes to stderr.
const log = (message: string) => void process.stderr.write(`${message}\n`);

async function main(): Promise<void> {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      'operation-capability': { type: 'string' },
      'operation-input': { type: 'string' },
      'timeout-seconds': { type: 'string' },
    },
  });
  const baseUrl = positionals[0];
  const seconds = Number(values['timeout-seconds'] ?? 60);
  if (!baseUrl || positionals.length > 1 || !(seconds > 0)) throw new Error('Expected a gateway URL.');
  const input: unknown = values['operation-input'] ? JSON.parse(values['operation-input']) : {};

  // One deadline bounds the whole walkthrough; Ctrl+C aborts it and lets disposal run.
  const stop = new AbortController();
  const timer = globalThis.setTimeout(() => stop.abort(new Error('Timed out.')), seconds * 1000);
  const interrupt = () => stop.abort(new Error('Interrupted.'));
  process.once('SIGINT', interrupt);

  const client = new CommunicationClient({ baseUrl, applicationId: 'moav-example-node' });
  try {
    const result = await walkthrough(client, stop.signal, log, {
      operationCapability: values['operation-capability'],
      operationInput: input,
    });
    process.stdout.write(`${JSON.stringify(result)}\n`);
  } finally {
    await client.dispose();
    globalThis.clearTimeout(timer);
    process.removeListener('SIGINT', interrupt);
  }
}

// No process.exit: the process must end because disposal released every handle.
main().catch((error: unknown) => {
  log(error instanceof Error ? `${error.name}: ${error.message}` : String(error));
  process.exitCode = 1;
});
