APPROVED

The M1 Vue reference application (`apps/demo`) meets all acceptance criteria, architectural guidelines, and ADR constraints:
- **Stack:** Vue 3, Vite, TypeScript, Vuetify 3, and Pinia. Consumes `@moav/client` strictly via the npm workspace.
- **Architectural Rules:** Verified by automated static analysis (`source-rules.test.ts`) to ensure zero direct usage of `fetch`, `WebSocket`, `SignalR`, or hardcoded fixture identities.
- **Discovery & Live Display:** Robust catalog parsing (`catalog.ts`), source/entity/signal picking (`StreamPicker.vue`), and live observation display with quality, timestamps, and exact numeric types (`LiveSignal.vue`).
- **Connection Lifecycle & Reconnect:** Manages connection states (`connecting`, `connected`, `interrupted`, `disconnected`), handles back/forward cache restoration (`pagehide`/`pageshow`), catalog revalidation on reconnect, and delivery gap recovery.
- **Playwright E2E & Unit Testing:** Comprehensive unit test suite (`vitest`) mocking the SDK boundary, plus Playwright e2e tests (`live-signal.spec.ts`) verifying descriptor discovery, live updates, dynamic descriptor mutation via route interception, and gateway termination detection.

### Notes (non-blocking)
- The test suite relies on Microsoft Edge (`channel: 'msedge'`) for Playwright tests, which is appropriate for the environment specified.
