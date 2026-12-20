# SDK and consumer contracts

Distribute Moav.Contracts, Moav.Client, Moav.Provider.Abstractions and Moav.Provider.Testing as NuGet packages and @moav/client as an independent npm package. The client packages have no provider, storage, gateway host, UI or Aspire dependencies. Generate TS REST types from OpenAPI. Hand-design the public interfaces and test SignalR envelopes in both languages.

| Service | Responsibility |
| --- | --- |
| Catalog | Manifest, revision caching, lazy schemas, search and stream resolution |
| Signals and Reports | Authoritative current queries, optional bounded subscribed cache, dynamic and typed subscriptions |
| History | Paged and iterative queries, aggregation, transitions, parent lookup, recovery and exports |
| Operations | Submit returning a handle or execute and await an outcome |
| Requests | Watch, get, cancel, query events and reconcile results |
| Health | Compatibility, diagnostics, connectivity, provider, storage and subscription state |

Use ICommunicationClient and CommunicationClient with language-native names. Configure base URL, application ID, timeouts and retry policies per client. No global state. REST is independent. ConnectAsync or connect explicitly starts real-time communication, checking compatibility first. Share concurrent connection attempts. Disconnect permits reuse. Disposal is idempotent, stops timers, reconnects and owned work, releases handles and owned transports, and prevents reuse.

C# supports direct construction, optional DI, injected HttpClient and ILogger, thread-safe BFF usage, CancellationToken, IAsyncDisposable and IAsyncEnumerable batches. Optional hosted integration lives outside core. TypeScript supports browser and Node, ES modules, declarations, source maps, callbacks or async iteration per handle, AbortSignal and explicit disposal. No mandatory reactive library.

Keep dynamic payloads safe with logical value kinds and checked accessors. Validate envelopes and representations by default. Offer strict full schema validation. Typed subscriptions require verified schema version and runtime validation before exposing T. TypeScript uses unknown and discriminated outcomes. Preserve exact numeric and timestamp representations. Distinguish connection, validation, compatibility, resource and subscription exceptions from terminal operation outcomes.

Retry safe REST calls up to three total attempts with jitter, Retry-After and caller deadline. Retry submissions only with the same key. Use a single retry owner. Retry initial and interrupted real-time connections immediately, then after 1, 2, 5, 10 and 30 seconds with jitter, capped at 30 seconds until stopped or permanently incompatible. Follow [recovery rules](api.md). Handle states are pending, initializing, live, interrupted, recovering, closed and faulted. Report stale cache provenance on disconnect.

## Reference consumers

- Vue 3, Vite, TypeScript, Vuetify 3 and Pinia use one shared SDK client. No direct endpoint access anywhere. Discover all sources, entities, signals, nested reports and operations. Resolve scenarios by capability. Accept schema-aware structured JSON input. Inspect lifecycle, results and cancellation. No JSONForms or provider presentation metadata.
- Compare up to 20 numeric streams across sources with original units, quality and timestamps. Support raw and aggregated investigation, state transitions, visible gaps, parent report drill-down and export. Application-owned live window defaults to five minutes, 20,000 observations per stream and 200,000 total. Disclose truncation. Persist only scoped, revalidated preferences. Release inactive interests. Keep health and active request tracking independent.
- Reference ASP.NET Core BFF owns one long-lived SDK client per gateway instance. A reusable optional manager shares only equivalent selections and delivery, quality, snapshot and recovery semantics. Reference count independent consumers, isolate queues and release on last unsubscribe. Prove two consumers, local transformation, background collection, upstream health, recovery and separate frontend contracts. Persist application checkpoints only with corresponding local records.
- Supply runnable C# and TypeScript examples for discovery, signal and report streaming, history and operations. Use public exports, deterministic cleanup and isolated package smoke tests. No hardcoded fixture IDs in the reference applications.
