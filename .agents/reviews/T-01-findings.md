- **`package.json:8`, `package-lock.json:22,543`, `docs/development.md:10`** — The implementation raises the binding Node compatibility floor from `>=20` to `>=20.19`. The locked `eslint-visitor-keys@5.0.1` also excludes earlier Node 20 releases. Select compatible tooling dependencies, restore `>=20`, regenerate the lockfile, and separately test and document the Node 20 compatibility floor as required by `docs/architecture/overview.md#build-and-release`.
- **`docs/development.md:44–45`** — Contributor instructions conflict with the binding orchestrator ownership rules. Document building and testing projects by path, using `VersionOverride` for missing dependencies, and reserving changes to `Moav.slnx` and `Directory.Packages.props` for the orchestrator at merge time.

## Notes (non-blocking)

- `docs/development.md:9` should specify SDK `10.0.405` or later compatible `10.0.x` versions. Earlier `10.0.4xx` patches do not satisfy the pin.
- Confirmed SDK `10.0.405`, Node `24.21.0`, one tracked lockfile, and executable mode `100755` for `scripts/verify.sh`.
- The `10.11.1` Extensions packages comply with the updated binding decisions.
- ESLint, Prettier, and empty-workspace build/test commands passed. Full verification scripts were not executed because they write dependencies and build outputs.
- The apparent `.agents/` regressions are changes made on `main` after branching and are absent from the merge-base diff.
- No files were edited.