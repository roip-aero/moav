Fixed both T-09 blockers.

- `subscription.ts` restores undelivered batches in arrival order and immediately resolves waiting iterator reads.
- `client.ts` rejects incompatible API majors before manifest validation.
- `round7.test.ts` adds four regression tests covering both fixes.

**Verification passed:** lint, formatting, build, and all 382 tests across 12 test files, including real-gateway integration.

Only `packages/client/**` changed. No commit created.