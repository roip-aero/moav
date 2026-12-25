T-92 is implemented and left uncommitted in the worktree. `npm run lint`, `npm run format:check` and the root `npm test` pass; after two added tests, the demo suite reran at 119 of 119. All 7 Playwright tests pass against the real gateway with `Provider=Demo`. There are no .NET projects in this task, so no `dotnet` commands or `Moav.slnx` or package changes apply, and there was no findings file to address.

| Acceptance criterion | What's in place |
|---|---|
| **Discovery tree (APP-01)** | Searchable tree of all three origins, built only from the catalog, including entities, nested categories, reports and signals. Non-numeric signals are listed but can't be selected. |
| **Up to 20 streams** | The 21st is refused with a visible message. Plain SVG charts, one per unit, plus a table with unit, validity, availability, freshness, source, both timestamps and delivery mode. No new dependency. |
| **Live window** | Limited to 5 minutes, 20,000 per stream and 200,000 total, with count truncation disclosed. Each limit and the 4 Hz cap has a controlled-time test. |
| **States and recovery (SUB-01, REC-01)** | Snapshot, live, interrupted, recovering and gaps are shown, and gaps are breaks in the line. Recovery uses the SDK's history backfill, or a snapshot if there is no history. Report subscriptions show the latest payload. |
| **Release and persistence** | Unit tests show `activeSubscriptionCount` returning to baseline. Saved selections are scoped by deployment, adapter and source, and stale or changed entries are dropped with a notice. |
| **Investigate in history** | Sends the numeric streams and visible interval to `stores/investigation.ts`. It targets a workspace with id `history`, so nothing opens until that workspace exists under that id. |
| **Playwright** | Three comparable signals and one report advance, survive a real connection cut, and are removed. Empty, loading and catalog-error states are asserted. |

**Choices I made that the task didn't specify**
- A line also breaks after silence longer than the signal's `staleAfterMs`.
- Duplicate and out-of-order observations don't replace the current value and aren't plotted.
- A changed unit counts as a type change.
- At most 10 report subscriptions.

**Limits**
- Most tests were written after the code, not before it.
- Leaving the workspace is covered only by unit tests, because Live is the only workspace so far.
- The browser test confirms delivery recovers after a cut, but not whether the chart line is broken or backfilled; unit tests cover both.

**Files** (all within the paths you gave me)
- `apps/demo/src/features/live/`: the old single-stream picker and view are replaced by a new store, components and small logic modules.
- `apps/demo/test/features/live/`: new tests. The old `store.test.ts` is rewritten, so its single-stream scenarios are gone; I re-added equivalents for page restore and catalog revalidation on reconnect, but not the older catalog-request race cases.
- `apps/demo/e2e/features/live.spec.ts`: rewritten.
