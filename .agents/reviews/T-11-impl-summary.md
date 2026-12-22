Implemented T-11 in nine files. Changes remain uncommitted.

- AppHost orchestrates SyntheticUavA and the Vue demo.
- Added PowerShell and Bash smoke tests with optional browser verification.
- Updated README, startup instructions, roadmap exit notes and requirements evidence.

**Verification passed**

| Check | Result |
|---|---:|
| Release build | 0 warnings, 0 errors |
| .NET tests | 676 passed |
| TypeScript SDK tests | 382 passed |
| Vue tests | 58 passed |
| Playwright | 2 passed |
| Full `scripts/verify.ps1` | Passed |

The browser smoke matched the same observation across C#, TypeScript and Vue. REST trace evidence is recorded in [docs/development.md](docs/development.md#smoke-test-and-trace-evidence).

Verification ran on Windows with Node 24. Node 20 and non-Windows execution remain unverified.