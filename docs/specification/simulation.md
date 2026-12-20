# Synthetic demonstration

## Three independently discoverable sources

The default full demo registers one adapter named demo.combined. It composes exactly two independently implemented UAV providers and one synthetic ground station. Each supplies one entity by default. These are fictional datasets with dimensionless values and arbitrary test clocks. The examples define fixtures only. Gateway core, SDKs and consumer code must never branch on these names.

| Source providerId | Entity | Report and sample fields | Independent behavior |
| --- | --- | --- | --- |
| demo.uav-a | unit-a | a.overview with sampleLevel, available, phase and nested readings | Declarative periodic generator with seeded random walk |
| demo.uav-b | unit-b | b.inspection with summary.score, labels and samples[] | Independent C# event generator and programmatic catalog, no dependency on A's engine |
| demo.station | desk-1 | station.activity with openViews, sessionState, queueDepth and counters[] | Local scripted activity, independent of both UAV streams |

The station is the third source, not a BFF or relay. It neither controls nor routes data to the UAVs. Include one comparable scalar with the same fictional unit in all three catalogs. For example, assign the respective paths /sampleLevel, /summary/score and /queueDepth distinct signal IDs and unit “count” for a comparison fixture. Other fields test enums, explicit nulls, booleans, nested data and arrays independently.

## Composition rules

1. The composition root selects Demo, SyntheticUavA, SyntheticUavB, GroundStation or Benchmark at startup. Combined mode is a fixed synthetic adapter. No runtime plug-in discovery or arbitrary aggregation.
2. Publish one validated immutable catalog. Preserve source providerId and source revision for every descriptor and occurrence. Use globally unique namespaced descriptor IDs in the combined catalog. Reject collisions, dangling references, ambiguous targets and missing mandatory source catalogs before readiness. Never silently rename or overwrite definitions.
3. Distinguish configured adapter instance ID from originating providerId. Retain origin when a source runs alone. Partition state, duplicate detection, storage, request routing, filtering and diagnostics by origin. Each source has independent time, seed, session, queue and health. Scope local entity names to origin.
4. Merge bounded source queues fairly, preserving per-source arrival order. Assign the gateway sequence on admission. Backpressure the corresponding synthetic producer. One blocked or paused source must not stall the other two. Report per-source status and aggregate degradation. Recover only the interrupted source when possible.
5. Route each operation to its registered owner. Validate target membership before admission. A scenario changes the selected source for all its consumers. Never silently broadcast to other sources. A test timeline may coordinate independent source changes explicitly. A disconnected source cannot receive work. Local simulator recovery controls may remain available when declared independently of data production.
6. Run the same applicable provider contract tests standalone and combined. Reconfigure by restart with unchanged SDKs, gateway logic and applications. Scope preferences by deployment, adapter and source. Preserve old historical provenance.

## Repeatability

Use schema-validated JSON definitions under synthetic/ for datasets, entities, generator settings, scenario profiles and benchmark definitions where applicable. Allow only registered generator types. Support constant, uniform, bounded walk, periodic, ramp, counter, toggle, weighted enum, fixed sequence, timestamp, array, object and permitted nulls. Keep correlated synthetic state in explicit provider code. No executable expressions.

Record dataset revision, engine version, per-source seed, start time, ordered inputs and scenario revision. Derive independent random streams using stable generator IDs. Use injected TimeProvider and controllable scheduling for real, accelerated and manual time. Equal inputs reproduce logical events and source times. Wall-clock receipt and network timing may differ. A reset or restart creates a new simulation session, resets generation and preserves history. Separate session identity from deterministic fixture content. A reset must allow new current values even if synthetic time rewinds. Fence previous-session late arrivals from replacing current state.

Expose supported pause, resume, reset, step, speed, scenario choice, sample generation and statistics through registered harmless operations. Discover scenario choices from operation schemas and semantic capabilities. Changes are observable in request history and activity events. Keep control execution available while production is paused. No arbitrary scripts or runtime scenario authoring.

## Anomaly tests

Apply bounded, composable behaviors before emission. Configure source, entity, report and generator selection. Validate behavior order, probability, duration, limits and finite or repeating timelines. Support immediate activation, explicit stop and return to normal. Use fixed ordering and fixtures to assert exact counts.

| Injection | Required observable outcome |
| --- | --- |
| Suppress optional field, report or all production | Absence and freshness changes, independently of connection status |
| Repeat origin session and observation ID | Two occurrences, one duplicate flag, unchanged current freshness |
| Delay an older observation | Preserved late occurrence, no current rollback |
| Invalid type or required field missing | Atomic rejection and bounded diagnostic |
| Schema-permitted null or unexpected range | Unavailable measurement or flagged valid measurement |
| Omit source time | Explicit fallback flag |
| Interrupt one source | Only its health and consumers degrade |
| Burst and slow consumer | Bounded queues, coalescing or visible gap |
| Pause vs silence | Intentional activity state distinct from unexpected silence |

Expose attempted, suppressed, emitted, duplicate, delayed and malformed counts through synthetic diagnostics. The gateway classifies observations independently. Gateway process interruption belongs in test infrastructure.

## Three-source acceptance walkthrough

Discover three origins without preconfigured report IDs. Subscribe to a comparable signal from each through one SDK client, then add a report subscription. Verify parent references resolve to the right source even when local occurrence IDs coincide. Interrupt B while A and the station continue. Inspect B's last eligible state, freshness and gaps. Restore B, reconcile snapshots and history, and verify no duplicate current updates. Change the station scenario and verify neither UAV generator changes. Repeat through the BFF with two downstream consumers, then restart in each standalone configuration.

M10 may add an isolated synthetic publisher and adapter using a wholly invented format. Keep it disabled by default, independent of gateway contracts and unnecessary for all core tests. No real addresses, wire definitions or platform behavior enter this project.
