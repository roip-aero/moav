# Moav.Provider.Abstractions

Ports a Moav provider adapter implements, and the immutable `IncomingReport` it produces.

| Port | Purpose |
| --- | --- |
| `IMetadataProvider` | Load one consistent catalog revision |
| `IReportSource` | Stream reports, honoring cancellation and backpressure |
| `IProviderLifecycle` | Initialize, start, stop and release |
| `IProviderHealth` | Expose connectivity, activity and transitions per source |
| `IOperationExecutor` | Optional: execute the operations the catalog declares |

The gateway stamps receipt time, sequence and session, so providers never supply them. Check an adapter with the
`Moav.Provider.Testing` package.
