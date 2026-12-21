- **`apps/demo/src/stores/moav.ts` and `apps/demo/src/components/LiveSignal.vue` — Retained observations can display incorrect units.** After a disconnect, a catalog retry can replace the descriptor while the previous observation remains visible as stale. A measurement of `5 m` could consequently appear as `5 ft` without conversion. Capture the unit alongside the accepted observation, or clear retained data when its descriptor changes. Add a regression test covering a catalog retry while disconnected with a changed unit.

## Notes (non-blocking)

- The workspace dependency, framework stack, catalog discovery and real-gateway Playwright checks satisfy the reviewed M1 requirements.
- Lint, formatting, tests and build were not executed because the review was restricted to read-only inspection.