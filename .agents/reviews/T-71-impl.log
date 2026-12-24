T-71 is implemented as `SharedSubscriptionManager` in `examples/Moav.Examples.Bff/Subscriptions/`. The changes are uncommitted in the worktree. All 39 tests passed, including five repeat runs of the final build. The test runs used controlled SDK fakes, not a real gateway.

**One trade-off to check.** A late consumer that wants a snapshot shares the existing upstream only while the manager still holds that snapshot and every batch since. The limit is half the queue capacity, so 128 batches by default. After that it gets its own upstream, which later consumers can share.

On a busy stream, sharing therefore mostly helps consumers that arrive close together. Live-only consumers (no snapshot) always share. The alternative is to rebuild current state inside the BFF, which means duplicating the gateway's quality and freshness rules. The criterion allows either, and I chose the one that can't produce wrong state.

**By acceptance criterion**

| Criterion | What was done |
| --- | --- |
| **Sharing key** | Streams are de-duplicated and sorted. The key covers stream kind, provider, entity, signal or report ID, delivery mode, interval, quality, snapshot and all recovery settings. It uses only public SDK contracts. |
| **One upstream, independent leases** | Concurrent equivalent acquisitions make one upstream call. Each changed key setting makes a separate one, and a failed first attempt doesn't block the next. |
| **Bounded queues** | A consumer that fills its queue is closed with `SharedSubscriptionOverflowException`. It can still read what was queued, in order, and the healthy consumer carries on. |
| **Lifecycle** | Tests cover cancellation, release racing reacquisition, upstream failure, recovery, repeated disposal and shutdown. The last release unsubscribes once and leaves no entries or queued items. |
| **Library and tests** | The library references only `Moav.Client`, and no gateway database is opened. The existing architecture tests pass (104). |

**Behaviour the BFF needs to know**
- **After a reconnect:** consumers get `Interrupted`, then `Resumed` with the new snapshot if the SDK provides one.
- **Backfill:** `RecoveryCompleted` says whether it was complete. It isn't guaranteed to arrive after the last recovered batch.
- **Report subscriptions:** the SDK defaults to dropping the oldest batch when its buffer is full. The manager then closes the shared subscription rather than lose data silently. Setting the client's overflow policy to `Fault` is recommended.
- **Manager-owned settings:** callers can't set the subscription ID, buffer capacity or overflow policy.

**For the orchestrator**
- Add `examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj` and `tests/Moav.Examples.Bff.Tests/Moav.Examples.Bff.Tests.csproj` to `Moav.slnx`.
- No new packages are needed.

**Checks**
- The Release build has no warnings or errors, and `dotnet format --verify-no-changes` is clean for both projects. There was no npm work.
- There was no `T-71-findings.md`, so there were no blockers to fix first.
- The main checkout's `GOAL.md` was outside my allowed folders, so I read the worktree copy. I did read the main checkout's `architecture.md`.
