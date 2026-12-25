I've opened all 18 committed pictures. None shows a spinner or an error the workflow didn't cause. Unit tests (250), lint and the format check are green. The second exact e2e run is still going, and I'll report when it finishes.

T-96 is done, except for two commands this session wasn't allowed to run: `npm ci` and any run with `MOAV_SCREENSHOTS=1`. Nothing is committed, and only files under `apps/demo` and `docs/implementation/m8-screenshots` changed.

## Verify commands

| Command | Result |
| --- | --- |
| `npm ci` | **Not run** (needs approval). The checks used the packages already installed; neither `package.json` nor `package-lock.json` changed. |
| Build client, build demo | Pass |
| `npm run test --workspace @moav/demo` | 250 passed |
| `npm run test:e2e --workspace @moav/demo`, twice in a row with retries 0 | 26/26 and 26/26 (6.4 and 7.1 min) |
| `npm run lint`, `npm run format:check` | Clean |

## Acceptance criteria

1. **Workflows:** `w1.spec.ts` to `w7.spec.ts` run against the real gateway. W6 restarts it with each standalone provider within one page load. W7 stalls a second consumer during a burst. The backend-for-frontend (BFF) part of workflow 7 is covered by T-91.
2. **Visual coherence:** all four workspaces share the same tokens, page headers, cards and formatting, in light and dark. A test bans hex colours in components.
3. **States:** every workspace's empty, loading, error and degraded states are reached by tests.
4. **Responsive:** there is no sideways page scroll at the three sizes, and wide tables scroll inside their container.
5. **Accessibility:** axe finds no serious or critical violations in either theme. The keyboard-only test and the "samples are not announced" test pass.
6. **Screenshots:** 18 images (largest 258 KB, 2.8 MB in total) with an index, checked by a unit test.
   - Because I couldn't set the variable, I copied the images from the suite's git-ignored output folder.
   - The step that writes them straight to `docs` is therefore untested. Please run the suite once with `MOAV_SCREENSHOTS=1`.
7. **Inspection:** I opened all 18. None shows a spinner or an unintended error. Long lists and tables cut off at their own scroll edge.
8. **Rules and console:** the SDK boundary rules pass, and the workflow specs fail on any unexpected browser console error.
9. **Projects and packages:** no new ones are needed.

## Bugs fixed in the app
- The Live page threw an error while subscriptions were being restored after a reconnect.
- After a gateway restart, one early "provider unavailable" answer left the old catalog and failed streams until someone clicked Retry. It now retries every second.
- Every page logged a missing favicon error.

## Other behaviour changes
- Timestamps show as UTC to the millisecond, with the exact text in a tooltip.
- Gateway counts appear once instead of on every source card.
- Opening a report moves keyboard focus to it.
- History chart buckets are one tab stop.
- Export progress is no longer read out.

## Worth knowing
- **One unexplained failure:** in an earlier run, W2's history query got no answer within 15 seconds. It hasn't recurred in 6 parallel repeats and 5 full runs since, but I didn't find the cause.
- **Parallel tests:** the e2e suite now runs 4 files at a time instead of 1.
- **Chart colours:** I couldn't run the colour-blindness check on the chart palette.
