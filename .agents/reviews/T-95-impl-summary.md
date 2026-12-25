T-95 is implemented as a new **Sources** workspace, and there was no earlier findings file to fix. Changes are uncommitted and only in files you listed:

- `apps/demo/src/features/sources/`
- `apps/demo/test/features/sources/`
- `apps/demo/e2e/features/sources.spec.ts`

**Test results**

| Check | Result |
| --- | --- |
| `npm run lint`, `npm run format:check` | clean |
| `npm test` | client 708 passed, 1 skipped; demo 188 passed |
| Demo Playwright suite, including the new sources test | 9 of 9 passed |

I ran no separate `dotnet build`, `dotnet test` or `dotnet format`, because I changed no .NET code. No new projects or packages are needed, so `Moav.slnx` and `Directory.Packages.props` need no changes.

**By acceptance criterion**

- **DEMO-01, APP-01 (source cards):** each discovered source has a card showing connectivity, activity, health, state-change time and last observation. "Paused (intentional)", "Silent (unexpected)" and "Interrupted" are shown as distinct states.
- **APP-02 (controls):** a control appears only if an operation of that source declares the matching `simulation.*` capability. Input names and scenario choices come from the input schema, so A shows `speed` and B shows `multiplier`. A source with no controls gets a read-only explanation, which only the unit data exercises.
- **SIM-02 (counts):** the provider's six counts sit beside the gateway's counts, each labelled with who produced them.
- **REL-01 (degradation and timeline):** the banner names only the affected source. The timeline records disconnect, reconnect, handle revalidation, backfill and gaps.
- **Targeting and status:** every button names its source and sends only to it. The card shows the request status, ID, result or error, and lets you re-check a lost outcome.
- **Playwright:** it interrupts and restores B while A and the station stay live, cuts and restores the client proxy, and changes the station scenario. The gateway's request list confirms that the station change sent nothing to either UAV.

**Limits to know about**

- **Gateway counts are not per source.** The diagnostics API only gives totals, so each card labels them "all sources together".
- **Interrupted sources accept only some controls.** The gateway admits `resume`, `reset`, `scenario` and `statistics`. Other buttons stay visible and show the rejection if pressed.
- **The timeline is partial outside this page.** Handle, backfill and gap events are recorded only while Sources is open, because its subscriptions are released when you leave. Disconnects and reconnects are still recorded after your first visit.
- **Not covered in the browser:** `step`, `reset`, `speed` and `sample` were never submitted there. Incomplete-backfill and lost-subscription handling is covered by unit tests only.
