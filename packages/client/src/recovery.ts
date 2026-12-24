import { delay, linkSignals, scheduleTimeout, throwIfAborted } from './abort.js';
import type { HistoryClient } from './history.js';
import type { SubscriptionHandle } from './subscription.js';
import { identity } from './history-validation.js';
import type { ReportObservation, SignalObservation } from './types.js';
import { MoavSubscriptionError } from './errors.js';

export async function backfill(history: HistoryClient, h: SubscriptionHandle, duration: number, parent: AbortSignal) {
  const timeout = new AbortController();
  const linked = linkSignals(parent, timeout.signal);
  const { signal } = linked;
  const to = Date.now();
  const from = h.interruptedAt;
  const range = { from: new Date(from).toISOString(), to: new Date(Math.max(to, from + 1)).toISOString() };
  const fail = (reason: string) => new MoavSubscriptionError('INCOMPLETE_RECOVERY', reason, h.subscriptionId);
  const timer = scheduleTimeout(() => timeout.abort(fail('Recovery timed out')), Math.min(duration, 2147483647));
  const keys = new Set(h.selection.streams.map(identity));
  const quality = h.ack.effective?.qualityPolicy ?? h.selection.qualityPolicy;
  function matches(o: SignalObservation | ReportObservation) {
    if (!keys.has(identity(o))) return false;
    if (quality === 'allObservations' || !quality) return true;
    if (o.flags.includes('duplicate')) return false;
    return (
      quality !== 'validMeasurements' ||
      (o.validity === 'valid' &&
        !o.flags.includes('outOfOrder') &&
        (!('availability' in o) || o.availability === 'present'))
    );
  }
  const drops = h.droppedBatches,
    gaps = h.discontinuities;
  try {
    if (to - from > duration || !h.checkpoint) throw fail('Checkpoint outside recovery window');
    // Scan one fixed boundary, then reconcile persistence lag once. Commits after
    // the second boundary belong to live delivery and must not prolong recovery.
    for (const reconcile of [false, true]) {
      let status;
      for (;;) {
        status = await history.availability(range, { signal });
        throwIfAborted(signal);
        h.snapshotCheckpoint = status.committedPosition;
        if (status.committedPosition.lineage !== h.checkpoint.lineage) throw fail('Storage lineage changed');
        const coverage = status.receiptCoverage;
        if (
          coverage.status !== 'complete' ||
          coverage.gaps.length ||
          Date.parse(coverage.requested.from) > from ||
          Date.parse(coverage.requested.to) < Date.parse(range.to)
        )
          throw fail('Incomplete recorder coverage');
        if (!reconcile || (!status.degraded && Number(String(status.recordingLagMs)) === 0)) break;
        await delay(50, signal);
      }
      for await (const page of history.recoveryPages(
        { after: h.checkpoint, through: status.committedPosition },
        { signal },
      )) {
        for (const item of page.items) {
          throwIfAborted(signal);
          if (Date.parse(item.report.receivedTimestamp) < to - duration)
            throw fail('Occurrence outside recovery window');
          const selected = h.reports ? [item.report].filter(matches) : item.signals.filter(matches);
          if (selected.length) h.recovered(selected, item.position);
          throwIfAborted(signal);
          if (h.droppedBatches !== drops || h.discontinuities !== gaps) throw fail('Delivery loss during recovery');
          h.checkpoint = item.position;
        }
      }
      throwIfAborted(signal);
      h.checkpoint = status.committedPosition;
    }
  } finally {
    clearTimeout(timer);
    linked.dispose();
  }
}
