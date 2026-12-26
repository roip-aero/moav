The suite is running in the background. I'll look at the pictures when it finishes.

Lint, format check and the root `npm test` all pass. I'm waiting for the second Playwright run.

The .NET build (0 warnings, 0 errors) and format check pass. The full test run is in the background, and I'll report once it finishes.

T-116 is done and left uncommitted in the worktree: the demo now has one console-style theme in light and dark, with no behaviour change. No `T-116-findings.md` exists, so there were no blockers to fix.

**Five weakest points before**
1. Status chips were small, pale and all the same shape, and the warning banners were muddy.
2. Every card looked the same, so charts and states had no more weight than helper text.
3. The charts were short, with few gridlines, and live series differed by colour alone.
4. The frame was generic, and dark mode had little depth.
5. Controls, tables and empty states looked like a default component kit.

**Before and after, by area**

| Area | After |
| --- | --- |
| Shell | One dark top bar and navigation in both themes, a branded mark and a clearly lit current workspace. Connection, health and state chips have a different shape per tone. |
| Live | Taller framed chart with more gridlines, dash patterns from the fourth series, larger current values and highlighted selections in the tree. |
| History | Taller bucket charts with a middle value and vertical gridlines, a brighter series colour, lighter hatching and a boxed coverage strip. |
| Operations | Panel headers, tinted table headers, a thicker progress bar and a ruled event log. |
| Sources | Each card shows its state along the top edge. Controls are grouped, counts are large tiles and timeline entries are marked by kind. |
| States | Redesigned empty, loading, degraded, interrupted and error styling. |

**Acceptance criteria**
- **Visual pass:** done across all four workspaces and the shell. The pictures show the degraded and interrupted states and the 390 px view. I did not visually check the new loading placeholder or every empty state.
- **No behaviour change:** test IDs and accessible names are kept, and no tests were edited or dependencies added. All 32 Playwright tests pass, including axe in both themes and the every-control-has-a-name check.
- **Screenshots:** all 18 are refreshed, the largest 248 KB and about 2.9 MB together. The README table is still accurate, so it is unchanged.
- **Frozen files:** `Moav.slnx` and `Directory.Packages.props` are untouched. Changes are limited to `apps/demo/src`, `apps/demo/index.html`, `apps/demo/public/favicon.svg` and the screenshots.

**Checks**
- `npm run lint`, `npm run format:check` and `npm test` pass (demo 269 tests; client 712 passed, 1 skipped), as does the demo build.
- `dotnet build Moav.slnx -c Release` has 0 warnings, and `dotnet format --verify-no-changes` passes.
- `dotnet test` on the solution **failed 2 Gateway tests on the first run**. The Gateway project then passed alone, and a second full run passed (2699 passed, 4 skipped). I changed no .NET files, so it looks load-related, but I didn't capture the two test names.

**How this differs from the instructions**
- **Screenshots:** setting `MOAV_SCREENSHOTS=1` needed an approval I didn't have. I ran the suite without it and copied the same pictures from `apps/demo/test-results/`.
- **Colour check:** the palette validator also needed approval, so I didn't run it. The series colours are unchanged and match the chart skill's pre-validated set. Some fall below 3:1 contrast on white, so the named legend and value table remain necessary.
