import { connect, createServer } from 'node:net';
import type { Socket } from 'node:net';

/** A loopback TCP relay whose connections a test can cut and restore, or stall. */
export interface TcpProxy {
  readonly url: string;
  /** Drops every connection and refuses new ones until `restore()`. */
  cut(): void;
  restore(): void;
  /** Stops reading what the target sends, as a client that cannot keep up does. Connections stay open. */
  stall(): void;
  resume(): void;
  stop(): Promise<void>;
}

export async function startTcpProxy(targetPort: number): Promise<TcpProxy> {
  /** Each client connection by its connection to the target. */
  const relays = new Map<Socket, Socket>();
  let open = true;
  let stalled = false;
  const server = createServer((client) => {
    if (!open) {
      client.destroy();
      return;
    }
    const upstream = connect(targetPort, '127.0.0.1');
    relays.set(upstream, client);
    for (const [socket, peer] of [
      [client, upstream],
      [upstream, client],
    ] as const) {
      socket.on('error', () => socket.destroy());
      socket.on('close', () => {
        relays.delete(upstream);
        peer.destroy();
      });
    }
    client.pipe(upstream);
    if (!stalled) upstream.pipe(client);
  });
  await new Promise<void>((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  const address = server.address();
  if (!address || typeof address !== 'object') {
    throw new Error('The proxy has no port.');
  }
  const destroyAll = (): void =>
    relays.forEach((client, upstream) => {
      client.destroy();
      upstream.destroy();
    });
  return {
    url: `http://127.0.0.1:${address.port}`,
    cut() {
      open = false;
      destroyAll();
    },
    restore() {
      open = true;
    },
    stall() {
      stalled = true;
      relays.forEach((_, upstream) => {
        upstream.unpipe();
        upstream.pause();
      });
    },
    resume() {
      if (!stalled) return;
      stalled = false;
      relays.forEach((client, upstream) => upstream.pipe(client));
    },
    stop() {
      destroyAll();
      return new Promise<void>((resolve) => server.close(() => resolve()));
    },
  };
}
