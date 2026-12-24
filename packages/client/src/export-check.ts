import { MoavProtocolError } from './errors.js';

function requireComplete(ok: unknown): asserts ok {
  if (!ok) throw new MoavProtocolError('export', '$', 'incomplete or invalid export');
}

// The gateway writes manifest.json last. Keep a bounded suffix for that entry
// and the central directory, independent of the size of the NDJSON streams.
export class ExportCheck {
  readonly #tail: Uint8Array;
  #length = 0;
  #quoted = false;
  #fields = 1;
  #rows = 0;
  #newline = false;
  constructor(
    private readonly format: 'zip' | 'csv',
    private readonly headers: Headers,
  ) {
    requireComplete(
      headers.get('content-type')?.split(';')[0]?.trim() === (format === 'zip' ? 'application/zip' : 'text/csv'),
    );
    this.#tail = new Uint8Array(format === 'zip' ? 4 * 1024 * 1024 : 0);
  }
  push(bytes: Uint8Array) {
    if (this.format === 'csv') {
      for (const b of bytes) {
        if (b === 34) this.#quoted = !this.#quoted;
        this.#newline = !this.#quoted && b === 10;
        if (!this.#quoted && b === 44) this.#fields++;
        if (this.#newline) {
          requireComplete(this.#fields === 17);
          this.#fields = 1;
          this.#rows++;
        }
      }
    } else {
      const size = this.#tail.length;
      const offset = this.#length % size;
      const first = Math.min(bytes.length, size - offset);
      this.#tail.set(bytes.subarray(0, first), offset);
      if (bytes.length > first) this.#tail.set(bytes.subarray(first, first + size));
      if (bytes.length > size) {
        const end = (this.#length + bytes.length) % size;
        this.#tail.set(bytes.subarray(bytes.length - size + end), 0);
        this.#tail.set(bytes.subarray(bytes.length - size, bytes.length - size + end), end);
      }
    }
    this.#length += bytes.length;
  }
  async finish() {
    const length = this.headers.get('content-length');
    if (length !== null && !this.headers.has('content-encoding')) requireComplete(this.#length === Number(length));
    if (this.format === 'csv') {
      requireComplete(this.#rows && this.#newline);
      return;
    }
    const start = Math.max(0, this.#length - this.#tail.length);
    const data = new Uint8Array(this.#length - start);
    const offset = start % this.#tail.length;
    data.set(this.#tail.subarray(offset, offset + data.length));
    if (offset) data.set(this.#tail.subarray(0, offset), data.length - offset);
    const view = new DataView(data.buffer);
    const u32 = (i: number) => view.getUint32(i, true);
    const u16 = (i: number) => view.getUint16(i, true);
    const end = data.length - 22;
    requireComplete(end >= 0 && u32(end) === 0x06054b50);
    let dir = u32(end + 16) - start;
    let stop = end;
    if (end >= 76 && u32(end - 20) === 0x07064b50) {
      stop = Number(view.getBigUint64(end - 12, true)) - start;
      requireComplete(stop >= 0 && u32(stop) === 0x06064b50);
      dir = Number(view.getBigUint64(stop + 48, true)) - start;
    }
    requireComplete(dir >= 0);
    const names = new Set<string>();
    const decoder = new TextDecoder();
    let last = -1;
    for (let i = dir; i < stop;) {
      requireComplete(i + 46 <= stop && u32(i) === 0x02014b50);
      const name = decoder.decode(data.subarray(i + 46, i + 46 + u16(i + 28)));
      names.add(name);
      last = name === 'manifest.json' ? i : -1;
      i += 46 + u16(i + 28) + u16(i + 30) + u16(i + 32);
      requireComplete(i <= stop);
    }
    requireComplete(last >= 0 && ['catalog.json', 'reports.ndjson', 'signals.ndjson'].every((n) => names.has(n)));
    let local = u32(last + 42) - start;
    if (u32(last + 42) === 0xffffffff) local = Number(view.getBigUint64(last + 46 + u16(last + 28) + 4, true)) - start;
    requireComplete(local >= 0 && local + 30 < dir && u32(local) === 0x04034b50);
    const pos = local + 30 + u16(local + 26) + u16(local + 28);
    const size = u32(last + 20);
    requireComplete(pos + size <= dir && u32(last + 24) <= 16 * 1024 * 1024);
    const bytes = data.slice(pos, pos + size);
    let stream = new Blob([bytes]).stream();
    if (u16(last + 10) === 8) {
      // Node 20 supports gzip but lacks deflate-raw. ZIP and gzip use the same
      // DEFLATE payload, CRC32 and uncompressed size. Wrap just the manifest
      // so the standard streaming decoder also verifies its checksum.
      const header = new Uint8Array([31, 139, 8, 0, 0, 0, 0, 0, 0, 255]);
      const trailer = new Uint8Array(8);
      const fields = new DataView(trailer.buffer);
      fields.setUint32(0, u32(last + 16), true);
      fields.setUint32(4, u32(last + 24), true);
      stream = new Blob([header, bytes, trailer]).stream().pipeThrough(new DecompressionStream('gzip'));
    } else requireComplete(u16(last + 10) === 0);
    const reader = stream.getReader();
    let text = '',
      count = 0;
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      count += value.length;
      if (count > u32(last + 24)) {
        await reader.cancel();
        requireComplete(false);
      }
      text += decoder.decode(value, { stream: true });
    }
    requireComplete(
      count === u32(last + 24) && (JSON.parse(text + decoder.decode()) as { complete?: boolean }).complete === true,
    );
  }
}
