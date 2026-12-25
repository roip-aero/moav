import { MoavApiError } from '@moav/client';
import type { CatalogManifest, OperationDescriptor, RequestStatus } from '@moav/client';
import type { StatusTone } from '../../tokens';

/** The gateway's code for a result that violates the operation's output schema. */
export const INVALID_OUTPUT_CODE = 'PROVIDER_OUTPUT_INVALID';

/** A lifecycle status, or one of the two cases the wire status alone does not tell. */
export type ShownStatus = RequestStatus | 'invalidOutput' | 'rejected';

export interface StatusLook {
  readonly label: string;
  readonly glyph: string;
  readonly tone: StatusTone;
  readonly variant: 'tonal' | 'outlined' | 'flat';
}

export const STATUS_LOOKS: Readonly<Record<ShownStatus, StatusLook>> = {
  accepted: { label: 'Accepted', glyph: '…', tone: 'info', variant: 'outlined' },
  running: { label: 'Running', glyph: '▶', tone: 'info', variant: 'tonal' },
  cancellationRequested: { label: 'Cancellation requested', glyph: '◌', tone: 'warning', variant: 'outlined' },
  succeeded: { label: 'Succeeded', glyph: '✓', tone: 'success', variant: 'tonal' },
  failed: { label: 'Failed', glyph: '✕', tone: 'error', variant: 'tonal' },
  invalidOutput: { label: 'Invalid output', glyph: '△', tone: 'error', variant: 'outlined' },
  rejected: { label: 'Rejected', glyph: '⊗', tone: 'error', variant: 'flat' },
  cancelled: { label: 'Cancelled', glyph: '⊘', tone: 'neutral', variant: 'tonal' },
  timedOut: { label: 'Timed out', glyph: '◷', tone: 'warning', variant: 'tonal' },
  indeterminate: { label: 'Indeterminate', glyph: '?', tone: 'warning', variant: 'flat' },
};

export function shownStatus(status: RequestStatus, errorCode?: string): ShownStatus {
  return status === 'failed' && errorCode === INVALID_OUTPUT_CODE ? 'invalidOutput' : status;
}

export function isTerminal(status: RequestStatus): boolean {
  return status !== 'accepted' && status !== 'running' && status !== 'cancellationRequested';
}

/** Identity of one operation version of one source. */
export function operationKey(providerId: string, id: string, version: number): string {
  return JSON.stringify([providerId, id, version]);
}

export function keyOf(operation: OperationDescriptor): string {
  return operationKey(operation.providerId, operation.id, operation.version);
}

export interface OperationGroup {
  readonly providerId: string;
  readonly title: string;
  readonly operations: readonly OperationDescriptor[];
}

export function groupBySource(
  operations: readonly OperationDescriptor[],
  catalog: CatalogManifest | null,
): OperationGroup[] {
  const groups = new Map<string, OperationDescriptor[]>();
  for (const operation of operations) {
    const group = groups.get(operation.providerId);
    if (group) group.push(operation);
    else groups.set(operation.providerId, [operation]);
  }
  return [...groups].map(([providerId, list]) => ({
    providerId,
    title: catalog?.sources.find((s) => s.providerId === providerId)?.displayName || providerId,
    operations: list,
  }));
}

/** Entities the target policy allows. An empty type list allows every entity of the source. */
export function eligibleEntities(operation: OperationDescriptor, catalog: CatalogManifest | null) {
  if (!catalog || operation.target.requirement === 'none') {
    return [];
  }
  const types = operation.target.entityTypes;
  return catalog.entities.filter(
    (e) =>
      e.providerId === operation.providerId &&
      (!types.length || (e.entityType !== undefined && types.includes(e.entityType))),
  );
}

/** What is wrong with the chosen target, or `undefined`. */
export function targetProblem(
  operation: OperationDescriptor,
  catalog: CatalogManifest | null,
  entityId: string,
): string | undefined {
  if (!entityId) {
    return operation.target.requirement === 'required' ? 'This operation needs a target entity.' : undefined;
  }
  return eligibleEntities(operation, catalog).some((e) => e.id === entityId)
    ? undefined
    : 'This entity is not a target of the operation.';
}

export type ParsedTimeout = { readonly value: number | undefined; readonly error?: never } | { readonly error: string };

/** Blank keeps the operation's default. */
export function parseTimeout(operation: OperationDescriptor, text: string): ParsedTimeout {
  const trimmed = text.trim();
  if (!trimmed) {
    return { value: undefined };
  }
  const { minimumMs, maximumMs } = operation.timeout;
  const value = Number(trimmed);
  return /^\d+$/.test(trimmed) && value >= minimumMs && value <= maximumMs
    ? { value }
    : { error: `Enter whole milliseconds from ${minimumMs} to ${maximumMs}, or leave it empty.` };
}

/**
 * True when the gateway said it did not accept the submission. Anything else (network failure, unreadable answer,
 * server error) leaves open whether the request exists.
 */
export function isDefiniteRejection(error: unknown): error is MoavApiError {
  if (!(error instanceof MoavApiError)) {
    return false;
  }
  return error.status === 503 || (error.status >= 400 && error.status < 500 && error.status !== 408);
}

/** A random identifier; unlike `randomUUID` it also works on a plain-HTTP origin. */
export function randomId(): string {
  return [...crypto.getRandomValues(new Uint8Array(16))].map((b) => b.toString(16).padStart(2, '0')).join('');
}
