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
  const interrupted = h.interruptedAt;
  // The newest delivered receipt is gateway time, so it still bounds the outage when the client clock is ahead.
  const from = Math.max(Math.min(interrupted, h.newestReceipt ?? interrupted), to - duration);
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
    if (to - interrupted > duration || !h.checkpoint) throw fail('Checkpoint outside recovery window');
    // Coverage of the pinned range is the only completeness evidence. Unknown without gaps means the recorder has
    // not reached the end of the range yet; the recovery deadline bounds the wait.
    const covered = async (lineage: string) => {
      for (let pause = 50; ; pause = Math.min(pause * 2, 1000)) {
        const status = await history.availability(range, { signal });
        throwIfAborted(signal);
        h.snapshotCheckpoint = status.committedPosition;
        if (status.committedPosition.lineage !== lineage) throw fail('Storage lineage changed');
        const coverage = status.receiptCoverage;
        if (
          coverage.status === 'partial' ||
          coverage.gaps.length ||
          Date.parse(coverage.requested.from) > from ||
          Date.parse(coverage.requested.to) < Date.parse(range.to)
        )
          throw fail('Incomplete recorder coverage');
        if (coverage.status === 'complete') return status;
        await delay(pause, signal);
      }
    };
    // Scan one fixed boundary, then whatever committed meanwhile. Commits after
    // the second boundary belong to live delivery and must not prolong recovery.
    for (const second of [false, true]) {
      const status = await covered(h.checkpoint.lineage);
      for await (const page of history.recoveryPages(
        { after: h.checkpoint, through: status.committedPosition },
        { signal },
      )) {
        for (const item of page.items) {
          throwIfAborted(signal);
          // A long-lived subscription's checkpoint precedes commits it already delivered live. Those older than
          // the window are skipped: their identities are no longer retained.
          const old = Date.parse(item.report.receivedTimestamp) < interrupted - duration;
          const selected = old ? [] : h.reports ? [item.report].filter(matches) : item.signals.filter(matches);
          if (selected.length) h.recovered(selected, item.position);
          throwIfAborted(signal);
          if (h.droppedBatches !== drops || h.discontinuities !== gaps) throw fail('Delivery loss during recovery');
          h.checkpoint = item.position;
        }
      }
      throwIfAborted(signal);
      h.checkpoint = status.committedPosition;
      const lag = Number(status.recordingLagMs);
      if (!second && lag > 0) await delay(Math.min(lag, 1000), signal);
    }
  } finally {
    clearTimeout(timer);
    linked.dispose();
  }
}
