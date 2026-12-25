T-94 is implemented and its checks pass. There was no T-94 findings file, nothing is committed, and all changes are inside your owned paths.

**Acceptance criteria**
- **APP-02, listing:** operations come from `getOperations`, grouped by source, with version, capabilities, target policy, timeout bounds, cancellable and progress support. No operation ID is hardcoded and JSONForms isn't used.
- **APP-02 / ADR-015, input:** the JSON editor is seeded from the input schema and validated before submit, with violations listed by path. The target entity is offered or required per policy, and `timeoutMs` is bounded by the descriptor.
    - `compileSchema` reports only the first violation, so `schema.ts` also checks each keyword, property and item separately to list the rest. Inside `anyOf`, `oneOf` or `not`, only the first failure shows.
- **OPS-01:** the request ID shows as soon as the gateway returns 202. After an ambiguous failure, retrying the same input reuses the idempotency key, and an edited input gets a new one (Vitest).
- **OPS-02 / OPS-03:** the list and detail view show status, progress, event log, and result or error, and re-read unfinished requests after a reconnect. Each status has its own text and icon, and Cancel appears only for cancellable, unfinished requests.
- **Tracking:** it continues while other workspaces are open and releases its watch on stop. The list is capped at 100 with a truncation notice.
- **Playwright, workflow 4:** success with progress, client-side schema rejection, cancellation, timeout and invalid output all pass against `Provider=Demo`, plus a required-target check.

**Test results**

| Check | Result |
| --- | --- |
| `npm test` | client 708 passed, 1 skipped; demo 190 passed |
| `npm run lint`, `npm run format:check` | clean |
| Demo type check and build | pass, with Vite's warning about a chunk over 500 kB |
| `npm run test:e2e` (demo) | 9 of 9 passed |

- **Intermittent test:** `packages/client/test/requests-parity.test.ts` failed once on my first `npm test` run and passed on both later runs. It's outside this task's files, but it could trip your verify run.
- **.NET:** I added no .NET projects or packages, so there is nothing to add to `Moav.slnx` or `Directory.Packages.props`, and I ran no `dotnet` build, test or format step of my own.

**Design choices you might change**
- The request list shows only this browser tab's submissions, not everything on the shared gateway.
- A request the gateway refuses has no ID, so "Rejected" appears in the submit panel rather than in the list. Only unit tests cover it.
- After a page reload, tracking resumes when the Operations workspace is first opened. An unconfirmed submission's idempotency key doesn't survive the reload.

**Files added**
- `apps/demo/src/features/operations/`: `index.ts`, `store.ts`, `model.ts`, `schema.ts` and six `.vue` components
- `apps/demo/test/features/operations/`: `store.test.ts`, `schema.test.ts`, `fake-client.ts`
- `apps/demo/e2e/features/operations.spec.ts`
