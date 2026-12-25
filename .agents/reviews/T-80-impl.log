T-80 is complete and uncommitted in the worktree. No review findings file existed for it. I didn't edit `Moav.slnx` or `Directory.Packages.props`, and no new projects or packages are needed.

**Acceptance criteria**

| Criterion | How it is met |
| --- | --- |
| Optional ports and constants | `SyntheticPorts.cs` adds `ISyntheticSessions`, `IProviderDiagnostics` and the eight `simulation.*` constants, with XML docs. |
| API-01 routes | `/system/health`, `/system/provider` and `/system/diagnostics` are served. They carry only status fields and counters, with no payloads or stack traces. |
| ADR-004 isolation | A three-origin `ScriptedProvider` test shows that faulting one origin changes only that origin, the aggregate becomes `degraded`, and `/health/ready` returns 200. |
| SUB-01 and OPS-03 health hub | The hub sends the ack, then current health, then `HealthChanged` on transitions. Each subscriber has a one-slot queue that coalesces to the latest state. Tests cover a blocked client, unsubscribe and disconnect. |
| Admission | An origin that isn't Connected or Degraded gets 503 before anything is stored, except for resume, reset, scenario and statistics operations. Tests cover every connectivity state and capability, another origin, and paused activity. |
| Ports from `ComposedProvider` | The gateway reads health, diagnostics and sessions from it, and SyntheticUavA's health is exposed. |
| OpenAPI and TypeScript types | `rest.ts` is regenerated, and the drift check in `npm test` passes. |

**Flaky metrics test:** the suspected cause was wrong, as the test already listened only to its own host's meters. The failure I reproduced was at teardown: `requests.db` was still in use when the test tried to delete its folder. I added a bounded retry to that teardown in `RequestHostFactory.cs`; it still fails if the file stays locked, and no assertions changed.

My best guess for what holds the file is request-expiry work that shutdown doesn't wait for, but I haven't confirmed it. It could be worth a follow-up.

**Test results**

| Check | Result |
| --- | --- |
| Gateway tests, 3 runs after the fix | 317 passed, 2 skipped each time |
| Application tests | 592 passed |
| Architecture tests | 113 passed |
| Contracts tests | 101 passed |
| SyntheticUavA tests | 74 passed |
| `dotnet format --verify-no-changes` on the projects I own | clean |
| `npm run lint`, `format:check`, `npm test` | pass (client: 694 passed, 1 skipped; demo: 59 passed) |

**Behavior to know about**
- **History and request health:** changes to these reach hub subscribers within about 1 second, because they have no change event and are checked on a timer.
- **Subscription limit:** health subscriptions are capped by `Requests:MaxSubscriptionsPerConnection`.
- **Synthetic counts:** SyntheticUavA doesn't implement `IProviderDiagnostics`, so diagnostics lists no per-origin counts for it yet.
