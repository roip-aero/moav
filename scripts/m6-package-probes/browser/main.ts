// Browser probe page. The smoke runner copies this file to src/browser/ of the isolated TypeScript consumer, so both
// imports resolve from that installation: the SDK from the packed tarball, the selection from the example sources.
import { CommunicationClient } from '@moav/client';
import { selectStreams, signalStreams } from '../selection.js';

async function probe() {
  const client = new CommunicationClient({ baseUrl: window.location.origin, applicationId: 'moav-browser-probe' });
  const signal = AbortSignal.timeout(30_000);
  try {
    const catalog = await client.getCatalog({ signal });
    const streams = signalStreams(selectStreams(catalog, 2));
    await client.connect({ signal });
    const subscription = await client.subscribeSignals({ streams, delivery: 'everyObservation', signal });
    let observations = 0;
    for await (const batch of subscription) {
      observations = batch.observations.length;
      break;
    }
    await subscription.dispose();
    await client.dispose();
    return {
      revision: catalog.revision,
      signalIds: catalog.signals.map((s) => s.id),
      observations,
      state: client.connectionState,
    };
  } finally {
    await client.dispose();
  }
}

probe().then(
  (result) => Object.assign(window, { moavProbe: { result } }),
  (error: unknown) => Object.assign(window, { moavProbe: { error: String(error) } }),
);
