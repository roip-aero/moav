- **Invalid extraction paths pass readiness.** `src/Moav.Application/Catalog/SchemaPathChecker.cs` — `StepObject` accepts any undeclared property whenever `patternProperties` is nonempty. A closed object permitting only `^sensor_` therefore accepts `/missing`. Evaluate matching patterns and enforce `additionalProperties` when none match, or reject unsupported pattern schemas. Add regression tests for both value and timestamp paths.

- **Schema complexity limits can be bypassed.** `src/Moav.Application/Catalog/SchemaComplexity.cs` — Structural recursion escapes the expansion budget. A `child` property containing `allOf` with two references to `#` passes validation but doubles validation work at each nested level. Bound cumulative expansion through structural recursion at the configured maximum depth, or reject recursive fan-out. Add a regression test alongside the existing complexity tests.

- **Precision-sensitive range checks lose information.** `src/Moav.Application/Ingestion/SignalValueValidator.cs` — `TryGetNumber` converts exact decimal and 64-bit integer strings to `double`. For example, `"9007199254740993"` escapes an expected maximum of `9007199254740992`. Compare using exact numeric representations and test boundaries beyond IEEE 754's exact integer range.

- **Late duplicates lose their out-of-order flag.** `src/Moav.Application/Live/LiveState.cs` — Both `Commit` and `ApplyReport` skip ordering checks for duplicates. Replaying an older observation after a newer one produces only `Duplicate`, contrary to the processing-order requirement to flag earlier times independently. Calculate ordering flags before excluding duplicates from state updates. Test that both report and signal occurrences carry both flags while current state and freshness remain unchanged.

- **Payload depth enforcement traverses beyond the configured limit.** `src/Moav.Application/Ingestion/IngestionProcessor.cs` — `Depth` recursively traverses the entire payload before checking `MaxDepth`. A sufficiently deep provider-supplied `JsonElement` can exhaust the processor's stack instead of producing an atomic rejection. Stop traversal immediately when the configured depth is exceeded and add a regression test verifying rejection, diagnostic counting, unchanged state and continued processing of the next valid report.

## Notes (non-blocking)

The deterministic snapshot barrier, registration cleanup, admission-time stamping, bounded channel and fake-time freshness tests address their respective acceptance criteria. The new project references preserve the required transport-independent dependency direction.

Static review only. No files were edited and no builds or tests were run.