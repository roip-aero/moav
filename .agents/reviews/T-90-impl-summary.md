T-90 is implemented. All six verify commands pass: client and demo builds, 108 unit tests, 7 browser tests, lint and format check. There was no T-90 findings file, and nothing is committed.

**By acceptance criterion**

| Criterion | Result |
| --- | --- |
| Feature registry | Workspaces load from `src/features/<id>/index.ts` through `import.meta.glob`. Vitest covers ordering and duplicate ids. |
| Session store | `stores/session.ts` owns the single client and exposes connection state, catalog and revision, health, `client()` and `epoch`. Tests check one dispose per client across stop, resume and page hide/restore. |
| Investigation store | Set, clear and pruning on a new catalog revision are tested. |
| Live view | Moved to `features/live/`. The store tests changed only in imports and a fake `subscribeHealth`, and both original browser tests keep their assertions. |
| Shell | Connection state, health summary, theme toggle saved per deployment and adapter, and a keyboard-operable drawer below 960 px. |
| Shared states and tokens | All four components have Vitest coverage, and tokens are in `src/tokens.ts`. Empty, error with retry and degraded are also tested in the browser; loading is Vitest only. |
| Vuetify registration | Every listed component is registered. |
| E2E harness | `e2e/support/` starts the gateway (Demo by default, temporary history and request databases), a TCP proxy between the app server and the gateway, and restart on the same port. It cleans up after each test. |
| Source rules | Identities from every `synthetic/*/catalog.json` are now rejected under `src/`. |

**Files changed** (all under `apps/demo/`)
- **New:** `src/stores/{session,investigation}.ts`, `src/shell/`, `src/components/` (the four state components), `src/{tokens,theme}.ts`, new tests, `e2e/{shell,harness}.spec.ts`.
- **Moved:** the live view, its store and tests, the live spec and the process helpers. Git shows these as delete plus add.
- **Updated:** `App.vue`, `main.ts`, `lifecycle.ts`, the Vuetify plugin, `vitest.config.ts`, `source-rules.test.ts`, `index.html` and the README.

**For the orchestrator**
- **Stale doc links:** `docs/implementation/requirements.md` (lines 21 and 152) and `roadmap.md` (line 26) still point to `live-signal.spec`. The spec is now `apps/demo/e2e/features/live.spec.ts`. Those files are outside my ownership.
- **Projects and packages:** none to add. I changed no .NET projects, so I ran no `dotnet build`, `test` or `format`.

**Limits**
- **Test order:** I wrote most tests after the code, not before, so they were never seen failing.
- **One workspace so far:** switching between workspaces, including `investigation.open()` navigation, isn't tested in the browser yet.
- **Bundle size:** Vite now warns that the JavaScript bundle is 584 kB, over its 500 kB warning limit. Code-splitting the workspaces would be the fix if that matters.
