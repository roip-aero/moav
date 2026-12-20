# Moav glossary

| Term | Meaning |
| --- | --- |
| Provider | Adapter exposing a catalog, report stream, lifecycle and health to the gateway |
| Source | Independently identified origin of observations. A standalone provider supplies its own source. The combined demo preserves three origins |
| Entity | Named instance within a source, such as one fictional vehicle |
| Descriptor | Metadata describing a report, signal, entity or operation |
| Catalog | Immutable, revisioned snapshot of descriptors, schemas and capabilities |
| Report | Definition of a structured, coherent observation |
| Report observation | One received occurrence conforming to a report definition |
| Signal | Explicitly addressable measurement owned by one report definition |
| Signal observation | Measurement extracted from one report occurrence |
| Stream | Source, optional entity and signal or report identity within a deployment |
| Current state | Latest eligible observation plus availability, freshness and last valid measurement |
| Operation | Explicitly registered capability with input and output schemas |
| Request | Durably accepted invocation of an operation |
| Subscription | Consumer-owned selection of streams and a delivery policy |
| Scenario | Declared synthetic behavior or sequence of behaviors |
| Consumer | Application or backend using an SDK |
| BFF | Backend for frontend. An application-owned service presenting its own API to its frontend |
| Coverage | Evidence about continuity of gateway recording over a defined interval |
| Storage lineage | Identity of a persistent dataset across restarts, changed on reset |
