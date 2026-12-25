### H1. Accepted operations can execute after their origin disconnects

**Location:** `src/Moav.Application/Requests/Admission/RequestAdmissionService.cs:107`, `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:77`, `providers/Moav.Provider.SyntheticUavB/SyntheticUavBProvider.cs:303`

Connectivity is checked at admission only. The dispatcher subsequently invokes the executor without checking whether the origin is still connected.

**Failure scenario:** B accepts an interrupt scenario request and a speed change while both are queued. The interrupt executes first. The speed change then executes successfully against the disconnected source, although submitting the same operation at that point would return 503.

This violates `simulation.md` composition rule 5. The recovery exception should apply only to the explicitly permitted capabilities.

**Minimal fix:** Reuse the connectivity and recovery-capability check immediately before dispatch. Enforce the same decision atomically with provider control execution and test an already-accepted request crossing an interruption.

### M4. Health subscriptions accept events from an incorrect session or generation

**Location:** `src/Moav.Client/HealthClient.cs:198–204,304–314`, `src/Moav.Client/Internal/HealthWire.cs:35–39`, `packages/client/src/health.ts:117–122,190–197`

The C# implementation checks the subscription ID but does not bind the health acknowledgement and subsequent events to the expected gateway session and connection generation. TypeScript checks the session but does not verify the event generation against the acknowledgement.

**Failure scenario:** A stale or incorrectly routed envelope carries the current subscription ID and an obsolete generation. The SDK accepts its health snapshot and can overwrite newer state. C# also accepts an envelope from a different gateway session.

**Minimal fix:** Validate the acknowledgement against the verified connection identity, retain its generation, and reject mismatched events. Buffer early events until acknowledgement identity is established. Add equivalent negative fixtures in both SDKs.

### M5. C# health-handle cancellation can leave an unobserved exception

**Location:** `src/Moav.Client/Internal/HealthSubscription.cs:117`

`Close` stores the task returned by `stop.CancelAsync()` but never awaits it or otherwise observes its exception. The cancellation token is exposed to consumer callbacks.

**Failure scenario:** A consumer registers a cancellation callback that throws. Disposing the handle faults the cancellation task, while disposal completes without observing that fault. The task can subsequently raise `UnobservedTaskException`.

The explicit exception observation applied to `Ready` and `Completion` does not cover this task.

**Minimal fix:** Attach a fault-observing continuation or an asynchronous observer that logs cancellation-handler failures without blocking disposal. Test a throwing token registration.


Note for H1: fix it in the gateway application layer (request admission and dispatch: cancel or reject execution when the origin disconnects). Provider code belongs to a parallel task; do not edit providers/**.
