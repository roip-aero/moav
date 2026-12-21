Fixed all four T-09 findings in `packages/client/src/{client,subscription,validate}.ts` and added 11 regression tests in `packages/client/test/round6.test.ts`.

| Verification | Result |
|---|---|
| npm lint, format check, build | Passed |
| Client and root npm tests | 378 passed, including real gateway integration |
| Gateway Release build and format check | Passed |
| Gateway .NET tests | 58 passed, 3 failed |

The three gateway failures reproduced on rerun and are outside the permitted client-only scope. Two involve REST tests expecting `id` where the contract specifies `signalId`. The third concerns hub request-limit validation.

Integration was **not skipped**. No files outside `packages/client` were changed. No commit was created.