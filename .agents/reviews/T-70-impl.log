The parity fix is made, but **I haven't verified it by running anything**. `node scripts/m4-parity.mjs`, `npm test`, `npm run lint` and `npm run format:check` were all refused because they need approval.

**The fix**
- **Intended behaviour:** this is M6 parity. The TypeScript client now exposes a snapshot of 4 after a `historicalBackfill` reconnect, the same as C#.
- **`contracts/fixtures/m4-parity/expected.json`:** `snapshot: 4` is now part of the shared result for `historicalBackfill` and `reportBackfill`, and both keys are gone from `sdkSpecific`.
- **`scripts/m4-parity.mjs`:** removed the code that split those keys out and corrected the comment. Only the recovery error wording still differs between the SDKs.

**What I could check:** the raw outputs left by the earlier failing run (`artifacts/m4-parity/cs.json` and `ts.json`) are newer than the last source change. Both show `snapshot: 4` for both handles, matching the new expected values. That suggests the comparison will pass, but it isn't a test run.

**To finish, run these from `C:\Workspaces\wt-T-70`:**
```
npm test --workspace @moav/client
npm run lint
npm run format:check
```
The first one also runs the parity script.

**By acceptance criterion**

This round changed only the parity expectations. The notes below say where each criterion is covered in the existing work; I didn't re-review or re-test it.

| Criterion | Where it is covered |
|---|---|
| SDK-01: public exports and typed reads | `catalog.ts`, `typed.ts`, `index.ts`; `typed.test.ts` |
| VAL-01, SDK-02: strict validation and shared fixtures | `json-schema.ts`; `json-schema.test.ts`, `typed.test.ts` |
| SDK-02: bounded subscribed cache | `cache.ts`; `cache.test.ts` |
| REC-01: recovery snapshot | `subscription.ts`; `recovery.test.ts`, `sdk-parity-recovery.test.ts`, and the parity fixture above |
| SDK-02: retries, reconnect and disposal | `resources.test.ts` |
| SDK-01: existing exports, ESM build, Vue consumer | Not checked this round, including the Vue build and tests |
| Solution and package files | `Moav.slnx` and `Directory.Packages.props` are untouched, and this fix needs no new projects or packages |

`CHANGELOG.md` already records the snapshot change as a behaviour change. There was no `T-70-findings.md`, so there were no review blockers to fix. Nothing is committed.
