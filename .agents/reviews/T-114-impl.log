The full demo Playwright suite is still running in the background. When it finishes I'll rerun `npm run build` and then the Compose e2e.

T-114 is done: the Compose demo e2e now passes all 6 tests, including the two that failed. Nothing is committed.

**By acceptance criterion**

1. **Compose e2e:** `npx playwright test --config deploy/e2e/playwright.config.ts` gives 6 passed, including "is accessible and fits the page" at 375x812 and 1440x900.
2. **Every select combobox is named after its visible label:** all `v-select`s now go through a shared `SelectField.vue`. That covers Streams, Mode, Buckets, Time basis, Quality policy, the three flag filters, Format and Target entity. The demo has no `v-autocomplete`, and the native `<select>`s on Sources were left as they are.
    - Vuetify gives both the field frame and its input `role="combobox"`, but passes `aria-*` attributes only to the input. The component therefore sets `aria-label` on the frame after rendering. A Vuetify upgrade could change that markup, and the new test would then fail.
    - Visual design and behaviour are unchanged.
3. **Dev suite check:** `apps/demo/e2e/accessibility.spec.ts` now runs the deploy suite's unnamed-control check on every page at both viewports. It also checks that each select's name matches its label exactly. It failed on History with the same error before the fix.
4. **Existing tests:**

| Check | Result |
|---|---|
| Demo Playwright | 32 passed |
| `npm test`, client | 712 passed, 1 skipped |
| `npm test`, demo | 269 passed |
| `npm run lint`, `npm run format:check` | clean |

I didn't run `dotnet build`, `test` or `format`, since no .NET project changed. The type check last ran as part of `npm run build --workspace @moav/demo`, which succeeded on the final app source.

**Files changed** (all under `apps/demo/`)
- `src/components/SelectField.vue` (new)
- `src/features/history/QueryForm.vue`
- `src/features/history/ExportPanel.vue`
- `src/features/operations/SubmitForm.vue`
- `e2e/accessibility.spec.ts`
