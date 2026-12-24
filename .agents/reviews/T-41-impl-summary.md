Implemented T-41 on `agent/T-41-m3-gate-storage`. Changes are uncommitted.

### Acceptance criteria

| Criterion | Result |
|---|---|
| H3 — Consistent raw history and coverage | Fixed with retention-generation validation and retry |
| H4 — Active catalog preservation | Fixed with durable catalog pinning and A → B → A regression coverage |
| H6 — Metadata retention | Added bounded expiration tracking, retry cleanup and coverage compaction |
| H7 — Recovery memory | Added a 4 MiB estimated page budget while preserving whole occurrences |
| M4/M5 — Duplicate implementations | Consolidated retention and restoration paths |
| M6 — Crash coverage | Added an unclean SQLite reopen test |
| M7 — Active SQL cancellation | Added SQLite interruption and snapshot-release testing |
| L1 — Wire contracts | Added generated-type validation against a complete gateway response fixture |
| Protected files | `Moav.slnx` and `Directory.Packages.props` untouched |
| REST contract | Unchanged. OpenAPI drift check passed |

### Verification

- **Release builds** — five projects, zero warnings and errors.
- **Application tests** — 335 passed, three runs.
- **Gateway tests** — 142 passed, three runs.
- **npm tests** — 585 passed, three runs.
- **Formatting and lint** — all passed.
- **Constrained-memory recovery** — both tests passed with a 256 MiB managed heap limit.

The changes span SQLite storage, application history contracts, raw gateway endpoints, regression tests and the shared synthetic wire fixture.

**Implementation limits:** Expired-reference tracking retains the latest 4,096 expired positions. Older references become unknown. Recovery admits one oversized occurrence to ensure progress. The unclean-reopen test already passed against the existing storage behavior, so it closes a test coverage gap without demonstrating a pre-existing implementation failure.