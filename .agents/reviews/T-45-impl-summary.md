Implemented T-45 in the working tree without committing.

- Added precision-preserving numeric buckets and boolean/enum transitions.
- Preserved original observations, parent references, coverage, and pinned history boundaries.
- Added shared precision fixtures and tests for filtering, pagination, cancellation, and historical drill-down.
- Regenerated the TypeScript REST types.

Averages use exact arithmetic with nearest-even rounding at 28 fractional places or the greater input scale. Aggregate results must fit the requested limit.

**Verification passed** — 617 .NET tests, 585 npm tests, Release builds with zero warnings, formatting, lint, and OpenAPI drift checks.

No new projects or packages are required. `Moav.slnx` and `Directory.Packages.props` remain unchanged.