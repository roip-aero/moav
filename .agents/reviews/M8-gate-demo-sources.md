# M8 Milestone Gate Review: `demo-sources`

## Critical
*(None)*

## High

### H1. Malformed schema key string interpolation artifact
- **File & Line:** `apps/demo/src/features/sources/store.ts:95`
- **Concrete Failure Scenario:** `schemaKey` is defined using a corrupted string interpolation template containing a stray file path artifact: `${control.operation.inputSchema.schemaId} @docs\architecture\~$Moav-V1.pptx{control.operation.inputSchema.version}`. This causes schema cache lookups and storage to fail or mismatch across versions, resulting in simulation control input forms failing to resolve and remaining stuck in loading states.
- **Minimal Fix:** Correct the template literal to properly combine schema ID and version:
  ```ts
  const schemaKey = (control: DeclaredControl): string =>
    `${control.operation.inputSchema.schemaId}@${control.operation.inputSchema.version}`;
  ```

### H2. Invalid leading space in `@moav/client` import specifiers
- **File & Line:** `apps/demo/src/features/sources/model.ts:1-2`, `apps/demo/src/features/sources/store.ts:1-2`
- **Concrete Failure Scenario:** Module imports reference `' @moav/client'` with an accidental leading space. In TypeScript and Vite, this can cause module resolution failures (`Cannot find module`) or broken workspace dependency bundling.
- **Minimal Fix:** Remove the leading space from the import specifier strings:
  ```ts
  import { isLosslessNumber } from '@moav/client';
  import type { CatalogManifest, OperationDescriptor, OriginHealth } from '@moav/client';
  ```

## Medium

### M1. Potential overlapping poll requests on slow network responses
- **File & Line:** `apps/demo/src/features/sources/store.ts:489-494` (`tick`)
- **Concrete Failure Scenario:** `tick()` invokes `void poll()` every 2 seconds. If a network request takes longer than 2 seconds, concurrent overlapping `poll()` calls execute simultaneously against the gateway, risking race conditions in state updates (`learn`).
- **Minimal Fix:** Introduce a re-entrant guard boolean flag (`isPolling`) around `poll()`:
  ```ts
  let isPolling = false;
  async function poll(): Promise<void> {
    if (isPolling) return;
    isPolling = true;
    try {
      const [status, diagnostics] = await Promise.all([client.getProviderStatus(), client.getSystemDiagnostics()]);
      if (session.client() !== client) return;
      learn(status.sources, false);
      originCounts.value = diagnostics.sources;
      gatewayCounts.value = diagnostics.gateway;
      pollError.value = null;
    } catch (error) {
      pollError.value = describeError(error);
    } finally {
      isPolling = false;
    }
  }
  ```

## Low

### L1. Unhandled rejection possibility on stream subscription close promise
- **File & Line:** `apps/demo/src/features/sources/store.ts:443-446`
- **Concrete Failure Scenario:** `void handle.closed.then(...)` handles stream termination but lacks a `.catch()` fallback for potential unhandled rejections if closure handlers throw unexpectedly.
- **Minimal Fix:** Append `.catch(() => undefined)` to the promise chain:
  ```ts
  void handle.closed.then((info) => {
    if (probe.handle !== handle) return;
    probe.handle = undefined;
    probe.abort = undefined;
    probe.failures++;
    const why = info.error ? describeError(info.error) : 'the subscription closed';
    record('gap', probe.providerId, `Gap: observations may be missing, ${why}`);
    sync();
  }).catch(() => undefined);
  ```

---

**M8 demo-sources verdict: NOT READY** — High-severity defects in schema key formatting and package import specifiers prevent correct operation schema resolution and module bundling.
