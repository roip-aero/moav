# Moav.Contracts

Immutable public envelopes, identities, the quality model and errors of the Moav gateway API v1, with their JSON
serialization settings (`MoavJson`). It targets `net10.0` and has no package dependencies.

Applications normally get it through `Moav.Client`, and provider adapters through `Moav.Provider.Abstractions`.
64-bit integers and decimals stay invariant strings on the wire, and timestamps are UTC ISO 8601 strings.
