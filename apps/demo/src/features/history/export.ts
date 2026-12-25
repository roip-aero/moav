// Export transfer: chunks are held back until the SDK iterator completes, which is when it has verified the file.
import type { ExportRequest } from '@moav/client';

export const EXPORT_FORMATS: Readonly<Record<ExportRequest['format'], { label: string; type: string }>> = {
  zip: { label: 'ZIP (parent reports, schemas and coverage)', type: 'application/zip' },
  csv: { label: 'CSV (scalar values only, no coverage)', type: 'text/csv' },
};

/** Chunks are folded into blobs of this size, which the browser can keep outside the script heap. */
const PART_BYTES = 4 * 1024 * 1024;

export interface CollectOptions {
  readonly type: string;
  readonly signal: AbortSignal;
  readonly onProgress: (bytes: number) => void;
}

/** The whole export as one blob. Throws, leaving nothing to save, when the transfer fails or is cancelled. */
export async function collectExport(chunks: AsyncIterable<Uint8Array>, options: CollectOptions): Promise<Blob> {
  const parts: Blob[] = [];
  let pending: BlobPart[] = [];
  let pendingBytes = 0;
  let bytes = 0;
  for await (const chunk of chunks) {
    options.signal.throwIfAborted();
    pending.push(new Uint8Array(chunk));
    pendingBytes += chunk.length;
    bytes += chunk.length;
    if (pendingBytes >= PART_BYTES) {
      parts.push(new Blob(pending));
      pending = [];
      pendingBytes = 0;
    }
    options.onProgress(bytes);
  }
  options.signal.throwIfAborted();
  return new Blob([...parts, ...pending], { type: options.type });
}

export type SaveFile = (file: Blob, name: string) => void;

export function exportFileName(request: ExportRequest): string {
  const stamp = (text: string): string => text.replace(/[^0-9TZ]/g, '');
  return `history-${stamp(request.from)}-${stamp(request.to)}.${request.format}`;
}

/** Hands a finished file to the browser's download. */
export const downloadFile: SaveFile = (file, name) => {
  const url = URL.createObjectURL(file);
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
  // The download reads the URL after the click returns.
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
};
