- **Unbounded schema validation work** — `src/Moav.Application/Catalog/SchemaComplexity.cs` — `Expand` skips structural edges, while `RecursiveFanOut` checks only cyclic components. An acyclic chain of definitions that applies the next definition twice through `properties.child.allOf` can pass startup validation yet require exponentially many applications during ingestion. Bound cumulative expansion across structural edges up to the configured payload depth. Add a regression test with an unrelated shallow signal and a branching schema chain.

- **Invalid extraction paths can pass readiness** — `src/Moav.Application/Catalog/SchemaPathChecker.cs` — The walker ignores `const` and non-enum logical type constraints expressed through `enum`. For example, `/v/x` passes when `v` has `{"const":1}`, although it can never contain `x`. Account for these constraints when resolving paths, or explicitly reject unsupported schema constructs. Add readiness tests for impossible value and timestamp paths.

- **Valid enum catalogs can fail readiness** — `src/Moav.Application/Catalog/SchemaPathChecker.cs` — A signal declaring `["a","b"]` fails against `anyOf` branches permitting `["a"]` and `["b"]` respectively. Each branch is incorrectly required to admit the entire descriptor enum. Check each declared member against the complete disjunction and add a regression test.

- **Incomplete queue instrumentation** — `src/Moav.Application/Ingestion/IngestionMetrics.cs`, `src/Moav.Application/Ingestion/ReportPump.cs`, `src/Moav.Application/Live/SubscriptionQueue.cs` — Processing order step 6 requires instrumentation of queue depth, waits, overflow and shutdown. The meter exposes ingestion depth and report outcomes, but cooperative producer waits and subscription queue losses lack corresponding instruments. Add bounded-cardinality queue metrics and tests covering blocked writes, overflow and shutdown.

## Notes (non-blocking)

The deterministic snapshot-boundary test, registration cleanup, admission-time stamping, independent state, null retention, fake-time freshness and dependency direction are consistent with the binding decisions.

Review was static and read-only. No files were changed, and no builds or tests were run.