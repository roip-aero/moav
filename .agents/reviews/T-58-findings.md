APPROVED

### Summary
Task T-58 ("Expose operation execution and recoverable request handles in the TypeScript SDK") is fully implemented, robustly tested, and compliant with all architecture specifications, ADRs, and milestone M5 acceptance criteria (OPS-01, OPS-02, OPS-03).

### Key Strengths
- **Operation & Request APIs**: Complete coverage of catalog discovery, operation descriptors, submissions, execution helpers, detail inspection, event logging, cancellation, and advanced subscription/watch filtering (`all`, `requestIds`, `correlationIds`).
- **Idempotency & Precision**: Correct handling of `LosslessNumber` serialization without quote corruption, and safe REST retry semantics for keyed submissions.
- **Robust Reconciliation**: Thorough handling of connection loss, reconnection recovery, revision ordering (`#newer`), batch sequence gap detection, and state machine transitions per `requests.md`.
- **Testing**: Comprehensive unit tests and real gateway integration tests covering dropped 202 replays, terminal outcome discrimination (including declared nulls, missing results, validation failures), and independent handle disposal.
- **Documentation**: SDK README updated with clear usage examples and cancellation semantics.

### Notes (non-blocking)
- None.
