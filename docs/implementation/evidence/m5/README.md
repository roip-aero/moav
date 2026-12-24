# M5 exit evidence

On 2026-12-24 the tree at `12ef48a` plus the T-59 test additions passed the local checks below. No product code changed. The additions have run on Windows only and have not yet run in GitHub Actions. This record addresses finding H6 of the M5 gate review, the missing crash and parity exit gate. See the [requirements matrix](../../requirements.md#requirements) for status and the [roadmap](../../roadmap.md#m5--durable-requests) for scope.

## Verification run

Windows 11 10.0.26300, .NET SDK pinned to 10.0.405 by [global.json](../../../../global.json), .NET runtime 10.0.16, Node 24.21.0 and Vitest 4.1.12.

```powershell
dotnet build Moav.slnx -c Release
dotnet format Moav.slnx --verify-no-changes
dotnet test --solution Moav.slnx -c Release --no-build
dotnet test --project tests/<name>/<name>.csproj -c Release --no-build
npm run lint
npm run format:check
npm run build
npm test
```

The build had zero warnings. Per-project runs give the .NET counts. Their total matches the solution run.

| .NET project | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Moav.Architecture.Tests](../../../../tests/Moav.Architecture.Tests/) | 47 | 0 | 0 |
| [Moav.Contracts.Tests](../../../../tests/Moav.Contracts.Tests/) | 99 | 0 | 0 |
| [Moav.Domain.Tests](../../../../tests/Moav.Domain.Tests/) | 107 | 0 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../../../tests/Moav.Provider.SyntheticUavA.Tests/) | 74 | 0 | 0 |
| [Moav.Provider.Conformance.Tests](../../../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 | 0 |
| [Moav.Application.Tests](../../../../tests/Moav.Application.Tests/) | 590 | 0 | 0 |
| [Moav.Gateway.Tests](../../../../tests/Moav.Gateway.Tests/) | 281 | 0 | 2 |
| [Moav.Client.Tests](../../../../tests/Moav.Client.Tests/) | 314 | 0 | 2 |
| **.NET total (1,594)** | **1,590** | **0** | **4** |

| Vitest workspace | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [@moav/client](../../../../packages/client/test/) | 576 | 0 | 1 |
| [@moav/demo](../../../../apps/demo/) | 59 | 0 | 0 |
| **Vitest total (636)** | **635** | **0** | **1** |

Skipped tests are process roles that another test starts: the M4 parity host and drivers, the crash child and the TypeScript replay gateway. `Moav.Gateway.Tests` also passed three consecutive runs on its own with the same counts.

Not run: [verify.ps1](../../../../scripts/verify.ps1) as a script, a separate `dotnet restore` (the build restored), `npm ci` (the existing installation was used), Playwright, the smoke test and load measurements.

## Crash boundaries

[CrashTests](../../../../tests/Moav.Gateway.Tests/Requests/Crash/CrashTests.cs) starts a child process on a temporary `requests.db`. The child writes a ready file at the named barrier and the parent kills its process tree. A new dispatcher then recovers the same database. Waits are bounded and the parent removes the child and temporary directory. Each case checks the durable identity, state, event sequence, invocation log and replay by the same key. It also checks that a terminal record refuses a rewrite.

| Killed at | State on reopening | Events after recovery | Provider calls |
| --- | --- | --- | ---: |
| `before`: before the acceptance commit | No record | None. A resubmission is new and runs once | 0 before, 1 after resubmission |
| `accepted`: after the acceptance commit | Accepted | Accepted, Running, Succeeded | 1 |
| `overdue`: Accepted, past its deadline at restart | Accepted | Accepted, TimedOut | 0 |
| `incompatible`: Accepted, adapter changed at restart | Accepted | Accepted, Failed (`INCOMPATIBLE_OPERATION`) | 0 |
| `running`: after the Running commit, before the call | Running | Accepted, Running, Indeterminate | 0 |
| `invoked`: inside the provider call | Running | Accepted, Running, Indeterminate | 1 |
| `cancelling`: during CancellationRequested | CancellationRequested | Accepted, Running, CancellationRequested, Indeterminate | 1 |
| `terminal`: after the terminal commit | Succeeded | Accepted, Running, Succeeded | 1 |

The barrier kills a process. It does not simulate power loss, an operating system crash or a failing disk.

## Cross-SDK parity

[RequestParityTests](../../../../tests/Moav.Client.Tests/Requests/Parity/RequestParityTests.cs) and [requests-parity.test.ts](../../../../packages/client/test/requests-parity.test.ts) run the [shared cases](../../../../scripts/requests/parity.json) against the same synthetic operation catalog, each against its own gateway over REST and SignalR.

| Behavior | Expected in both SDKs |
| --- | --- |
| Equivalent submission with reordered input from a second client | Same request ID, `replayed` true, one invocation |
| Correlation-filtered watch with progress | Only the selected request, stage `step` |
| Explicit cancellation | `cancelled` |
| Invalid output | `failed`, `PROVIDER_OUTPUT_INVALID`, effect uncertain |
| Deadline | `timedOut` |
| Client without a hub connection | Wait returns the REST revision and result |
| Handle obtained after completion | Replay returns the authoritative result without a notification |
| Disposal of the submitting client | Accepted work and the other client continue |

The watch APIs differ. The C# watch delivers hints and the application reads REST after registration and on refresh. The TypeScript watch reads REST itself and delivers request details, including on registration. Only the TypeScript case checks that last step.

## Transition coverage

`Domain` is [RequestLifecycleTests](../../../../tests/Moav.Domain.Tests/Requests/RequestLifecycleTests.cs). `Cancel` is [DeadlineAndCancellationTests](../../../../tests/Moav.Application.Tests/Requests/Execution/DeadlineAndCancellationTests.cs). `Outcome` is [OutcomeAndProgressTests](../../../../tests/Moav.Application.Tests/Requests/Execution/OutcomeAndProgressTests.cs). `Crash` names a row of the table above. `Domain.Every_state_pair_is_allowed_or_forbidden` checks all 64 state pairs, and the rows below add executed paths.

| Legal transition | Executable tests |
| --- | --- |
| Accepted → Running | [DispatchTests](../../../../tests/Moav.Application.Tests/Requests/Execution/DispatchTests.cs) `Running_is_committed_before_the_first_provider_call`, Crash `accepted` |
| Accepted → Cancelled | Cancel `Queued_cancellation_is_immediate_and_repeatable` |
| Accepted → TimedOut | Cancel `Expired_queued_work_never_executes`, Crash `overdue` |
| Accepted → Failed | [RecoveryTests](../../../../tests/Moav.Application.Tests/Requests/Execution/RecoveryTests.cs) `Restart_resolves_uncertain_overdue_and_incompatible_work`, Crash `incompatible` |
| Running → Succeeded | Outcome `A_declared_null_result_succeeds_and_is_kept`, Crash `terminal` |
| Running → Failed | Outcome `Invalid_output_fails_with_an_uncertain_effect`, `Provider_exceptions_become_bounded_failures` |
| Running → TimedOut | Cancel `A_result_observed_at_the_deadline_does_not_beat_it`, both parity tests |
| Running → CancellationRequested | Cancel `Running_cancellation_waits_for_confirmation` |
| Running → Indeterminate | Cancel `Stopping_cancels_executions_and_leaves_unconfirmed_outcomes_indeterminate`, Crash `running`, `invoked` |
| CancellationRequested → Cancelled | Cancel `Running_cancellation_waits_for_confirmation`, both parity tests |
| CancellationRequested → Succeeded, Failed, TimedOut | Cancel `Cancellation_races_produce_one_terminal_revision` with `cancelFirst` true |
| CancellationRequested → Indeterminate | Crash `cancelling` |

| Forbidden rewrite or race | Executable tests |
| --- | --- |
| Terminal state to any state | Domain `Terminal_states_are_immutable`, every Crash case with a record, [TransitionTests](../../../../tests/Moav.Application.Tests/Requests/Sqlite/TransitionTests.cs) `Writes_report_stale_revisions_forbidden_changes_and_unknown_requests` |
| Late evidence after a terminal state | `TransitionTests.Late_evidence_never_changes_the_request_and_is_ignored_for_unknown_requests` |
| Two writers at one revision | `TransitionTests.Competing_writers_cannot_both_commit_the_same_revision` |
| Concurrent equivalent submissions | [AdmissionTests](../../../../tests/Moav.Application.Tests/Requests/Sqlite/AdmissionTests.cs) `Concurrent_equivalent_submissions_produce_one_identity_and_one_event` |
| Queued cancellation against dispatch | Cancel `Queued_cancellation_that_loses_to_dispatch_is_decided_again` |
| Cancellation against success, failure and timeout, both orders | Cancel `Cancellation_races_produce_one_terminal_revision` |
| Shutdown against dispatch | [ShutdownTests](../../../../tests/Moav.Gateway.Tests/Requests/Runtime/ShutdownTests.cs), [GateTests](../../../../tests/Moav.Application.Tests/Requests/Execution/GateTests.cs) `Closing_dispatch_keeps_queued_work_accepted_even_after_a_slot_opens_before_drain` |

## Coverage and limits

Branch coverage was **not measured**. No .NET or Vitest coverage collector is configured. The [targets](../../../specification/verification.md#test-suites) of 90% for request lifecycle, 85% for SDK core and recovery and 80% for application services are therefore unverified. The tables above are a mapping of behavior, not a coverage percentage.

Other limits:

- OPS-03 provider-wide scenario changes belong to M7.
- The TypeScript watch prunes completed identities after 500 completions on a connected watch. No test reaches that trigger.
- Linux, Node 20 and GitHub Actions results for the T-59 additions are pending.
