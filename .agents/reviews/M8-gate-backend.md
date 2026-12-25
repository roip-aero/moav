### Critical

### C1. Health subscription ignores updates after the first delivery
**File:** `packages/client/src/health.ts:208`, `src/Moav.Client/Internal/HealthSubscription.cs:113`
**Failure:** Both the TypeScript and C# health clients use a strict equality check against the `generation` received in the subscription acknowledgement. Since health generations increment on each change (representing the system state version), all subsequent health updates are silently ignored by the client once the initial state is established. This breaks the "live" monitoring of provider health.
**Minimal Fix:** Once the subscription state is `live`, accept any event for the matching `subscriptionId` where the `generation` is greater than or equal to the acknowledged baseline.

---

### High

### H1. Missing subscription ID check in JS health client
**File:** `packages/client/src/health.ts:205`
**Failure:** The `#onHealthChanged` callback in the TypeScript client verifies the `gatewaySessionId` but fails to check the `subscriptionId`. If a client maintains multiple health watches or if a previous subscription's events linger in the SignalR pipe, they will leak into and potentially corrupt the state of the wrong watch.
**Minimal Fix:** Add `if (change.subscriptionId !== this.#id) return;` to the callback logic.

### H2. Health transition skipping in GroundStation and SyntheticUavB providers
**File:** `providers/Moav.Provider.GroundStation/GroundStationProvider.cs:551`, `providers/Moav.Provider.SyntheticUavB/SyntheticUavBProvider.cs:570`
**Failure:** These providers use a single `pendingHealth` slot rather than a queue (unlike `SyntheticUavAProvider`). If multiple health transitions occur rapidly (e.g., during a scenario change that triggers an interruption then a recovery), intermediate states are lost if the previous one hasn't been published yet. This violates the `transition order` guarantee described in the code remarks and can cause the gateway to miss transient fault states.
**Minimal Fix:** Implement a bounded queue for health transitions (e.g., `HealthBacklog = 8`) similar to the `SyntheticUavAProvider` implementation.

---

### Medium

### M1. Simulation stepping precedence after resume
**File:** `providers/Moav.Simulation/Scheduling/SimulationScheduler.cs:208`
**Failure:** The `Poll` logic was modified to deliver `pendingSteps` before checking the `paused` flag. If a simulation is resumed while manual steps are still pending, those steps are delivered immediately at maximum speed. While possibly intended as a "catch-up", it is a behavior change that bypasses the time-based scheduler logic immediately after a `Resume` call.
**Minimal Fix:** Clear `pendingSteps` on `Resume()` or restore the `if (paused)` check around the stepping logic.

### M2. Connectivity check in RequestDispatcher uses potentially stale health state
**File:** `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:73`
**Failure:** The new execution gate checks `health.Current.Sources.Any(...)`. Because of **C1** and **H2**, the `Current` state in the gateway's view of the provider health may be stale or may have skipped the "Connected" state if it flickered. This can lead to valid simulation commands being rejected with `ProviderUnavailable` or commands being sent to a truly disconnected provider.
**Minimal Fix:** Ensure health transitions are queued (H2) and accepted by subscribers correctly (C1).

---

**M8 backend verdict: NOT READY** — The health subscription bug (C1) prevents clients from seeing any updates to provider connectivity or activity after the initial subscription, which is a core requirement for the M8 walkthrough and reliable operations.
