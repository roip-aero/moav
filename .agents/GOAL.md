# Goal · Implement roadmap M0 (Foundation) and M1 (First working vertical slice)

Source of truth: `docs/implementation/roadmap.md` (M0, M1), `docs/architecture/overview.md`,
`docs/specification/*.md`, `docs/decisions/README.md` (ADR-001…ADR-015), `GLOSSARY.md`.
Where this file and the docs disagree, the docs win.

## Done means

**M0 exit** · A clean checkout can restore, build deterministically, lint/format-check, start the
Gateway natively and through the Aspire AppHost, inspect `/health/live` and `/health/ready`,
observe a traced HTTP request, and shut down cleanly. Fast tests pass with no distributed
infrastructure and no OTLP exporter configured.

**M1 exit** · One generated observation from synthetic provider A reaches the C# SDK, the
TypeScript SDK and the Vue visualization with matching providerId, entityId, timestamp and value.
One provider only (`demo.uav-a`). The three-source demo is M7–M8 and out of scope here.

## Scope

M0
1. `global.json` pinning the .NET 10 SDK, `Moav.slnx`, `Directory.Build.props` (nullable,
   deterministic, analyzers, warnings as errors), `Directory.Packages.props` (central versions),
   `.editorconfig`, root `package.json` npm workspace with one lockfile, strict TypeScript,
   ESLint, Prettier.
2. `src/Moav.ServiceDefaults`, `src/Moav.Gateway`, `src/Moav.AppHost`: liveness, readiness,
   structured logging, metrics, tracing, safe HTTP defaults. Before a provider exists the gateway
   exposes only host probes and clearly reports data services as unavailable.
3. Fast repository verification script (`scripts/verify.*`), project dependency-direction checks,
   documented prerequisites and exact commands. No empty future projects.

M1
1. Shared JSON fixture (`synthetic/` or `contracts/fixtures/`) for `a.overview`: two fictional A
   entities, two numeric measurements, one boolean, one enum. Failing schema, stream-identity,
   snapshot and cancellation tests first. Test doubles use manually controlled time (TimeProvider).
2. Minimal immutable contracts (`Moav.Contracts`), provider ports (`Moav.Provider.Abstractions`),
   deterministic source A (`providers/Moav.Provider.SyntheticUavA`). Validate the catalog and
   prepare JSON Pointer extraction paths. Atomic rejection of an invalid report; independent
   current state per entity.
3. Bounded channel, single ordered processor, snapshot store (`Moav.Domain`/`Moav.Application`).
   REST: `/api/v1/system/info`, `/api/v1/catalog`, `/api/v1/signals`, `/api/v1/current/signals/query`.
   Thin SignalR hub `/hubs/v1/communication` (SubscribeSignals, Unsubscribe, Snapshot,
   SnapshotComplete, SignalBatch). Test: an observation arriving during snapshot initialization is
   neither lost nor applied twice.
4. Minimal C# (`Moav.Client`) and TypeScript (`packages/client`, `@moav/client`) SDKs: discovery,
   connect, subscribe, unsubscribe, dispose. Both run against a real local gateway with the same
   fixtures. Zero leaked subscriptions.
5. Vue 3 + Vite + TS app (`apps/demo`) consuming `@moav/client` through the workspace only.
   Discover a numeric stream, show live values. Browser automation (Playwright) verifies a changed
   descriptor is discoverable and disconnect is visible.
6. Startup instructions, trace evidence, end-to-end smoke test. No history, operations, scenarios
   or station controls.

## Constraints

- All data invented. No restricted ICDs, real logs, production addresses or network bridges (spec README "Scope and trust").
- Gateway core, SDKs and consumers never branch on fixture names (`demo.uav-a`, `unit-a`, …).
- Dependency direction per `docs/architecture/overview.md` "Proposed repository" table.
- Keep every increment runnable. Update `docs/implementation/requirements.md` / roadmap exit notes with actual evidence and known limits.

## Retry-cap policy (user decision, 2026-12-21)
When a task reaches its 3-fix-round cap with blockers left, it gets ONE extra fix round. After that round, run Codex once more, then merge unless the review finds a crash or a data-correctness bug. Any other remaining findings go into the final report as follow-ups. This applies to T-05 (approved rounds 4–6), T-09 (round 4) and any later task that hits the cap (T-06, T-07, T-08, T-10, T-11).

## Advisory Gemini review (user decision, 2026-12-21)
Every Codex review also runs Gemini (`gemini-3.5-flash-lite`, because the default model returns 503 for high demand) in parallel. Its output goes to `.agents/reviews/<id>-gemini-advisory.md`. The orchestrator triages Gemini's findings, but only Codex's verdict decides a merge. Set `ADVISORY_GEMINI=0` to skip it.

## Token budget (user decision, 2026-12-21)
To save Claude tokens, Gemini (`gemini-3.5-flash-lite`, via `.agents/bin/gemini-impl.sh`) implements T-11 and handles the remaining mechanical fix work. Codex reviews all of it. Claude only orchestrates: it dispatches work, triages findings, merges, and makes short verification runs. Claude subagents already in flight (T-06/T-07, T-08, T-09) finish their current round; any further rounds on those tasks go to Gemini, falling back to Codex when Gemini can't converge.

Update: Gemini free tier (250k input tokens/min) cannot sustain implementation sessions (T-06 r4 attempt hit 429 and made no changes). Implementation rounds therefore go to Codex (`codex-impl.sh <id> <instructions>`). The Codex reviewer then confirms its own findings are resolved, and Gemini gives the independent advisory review. Gemini remains the advisory reviewer.
