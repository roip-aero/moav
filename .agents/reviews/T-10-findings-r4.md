- **`apps/demo/src/stores/moav.ts` — Stale catalog after a failed initial connection.** If catalog discovery succeeds but `connect()` fails, `catalogCurrent` remains true. Reconnecting to a restarted gateway can therefore display live values with an outdated unit or descriptor. Invalidate the catalog and outstanding catalog requests on connection failure. Add a regression test covering a failed initial connection followed by a changed catalog.
- **`apps/demo/src/stores/moav.ts` — Silent stream replacement after catalog revalidation.** When a report changes from entity-scoped to unscoped, `applyCatalog()` releases the original stream but retains the selected signal. The selection watcher automatically subscribes to a different stream key. Clear `selection.signalId` whenever the desired stream fails `streamInCatalog()`. Test this transition with `followSelectedStream()` active and verify that an explicit selection is required.

## Notes (non-blocking)

- The existing workspace lockfile contains the demo and its declared dependencies.
- Lint, formatting, tests, build and Playwright execution were not independently verified during this read-only review.