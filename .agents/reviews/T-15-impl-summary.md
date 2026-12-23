Implemented T-15. **All seven Medium and two Low findings are fixed**, with deterministic regression coverage. Per-attempt nonce wire IDs are preserved.

Changes are confined to `packages/client/` across four source files, five test files, and the README.

**Public API:** No exported signature changes. Unconfirmed subscription cancellations now retire their connection after 30 seconds.

| Verification | Result |
|---|---|
| TypeScript build | Passed, zero warnings |
| Lint and format | Passed |
| SDK tests | 417 passed × 3 |
| Demo tests | 58 passed × 3 |

The integration suite exercised the Release gateway. No `.csproj` exists within the owned directory. The root workspace runner emitted an unrelated Node deprecation warning.

Changes remain uncommitted on `agent/T-15-ts-sdk-medium`.