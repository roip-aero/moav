Fixed the T-10 unit mismatch. Accepted observations now retain their original descriptor, and stale readings are cleared when a catalog reload changes the unit or value type.

Changed only `apps/demo/` files:
- `src/stores/moav.ts`
- `src/components/LiveSignal.vue`
- `test/store.test.ts`

Added regression tests confirming that `5 m` never becomes `5 ft` after a disconnect and catalog retry.

**All requested checks passed:** lint, formatting, build, 440 unit tests, and 2 real-gateway Playwright tests.

Changes remain uncommitted.