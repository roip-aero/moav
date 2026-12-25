I've written the T-103 Compose path, but **none of it has been run against Docker or the new checks**. In this session, `docker`, `node <script>` and `npx` commands all needed an approval I couldn't get. Four of your seven verify commands are therefore not run, and no image has ever been built.

| Verify command | Result |
| --- | --- |
| `node scripts/compose-check.mjs --self-test` | **Not run** |
| `node scripts/compose-check.mjs` | **Not run** |
| `node scripts/compose-smoke.mjs` | **Not run** |
| `npx playwright test --config deploy/e2e/playwright.config.ts` | **Not run** |
| `npm test --workspace @moav/demo` | 250 passed |
| `npm run lint` | Passed |
| `npm run format:check` | Passed |

I also ran the demo's existing `accessibility`, `shell`, `responsive` and `states` browser tests: 12 passed. There was no findings file to address.

**By acceptance criterion**

- **Services, profiles and volumes (DEP-01):** `deploy/compose.yaml` starts `gateway` and `demo` by default, with `bff` and `benchmark` profiles. History and requests use separate named volumes, and no third-party service runs alongside them. Not verified.
- **Network and hardening (ENV-01):** ports bind `127.0.0.1`, services talk over an internal network, containers are non-root with health checks, and allowed hosts and origins are explicit. Not verified.
    - Each published service also has its own edge network, because Docker can't publish ports from an internal-only one.
    - The demo's web server rejects unknown host names, since proxying would otherwise bypass the gateway's `AllowedHosts`.
- **Static check:** `scripts/compose-check.mjs` and a violating fixture are written. I checked them only by reading through them.
- **Smoke test (DEP-01, REL-01):** `scripts/compose-smoke.mjs` covers your list and also starts both profiles. **It was not run.**
- **Browser checks:** `deploy/e2e` covers landmarks, loading, empty and error states with recovery, axe, control names and both screen sizes. Not run.
- **Demo image and build context:** the image uses `npm ci` with the lockfile, and `.dockerignore` only lets named paths in. Not verified.
- **Projects and packages:** none to add. No .NET project changed, so I ran no `dotnet` commands.

**Choices to check**

- **App change:** I added accessible names to the header and main area in `apps/demo/src/App.vue`. I did this from reading the code, not from a failing check, although you limited source changes to fixing failures. Revert it if unnamed landmarks are enough, and drop the two names from `demo.spec.ts`.
- **Extra config:** `deploy/e2e/playwright.local.config.ts` runs the same browser tests without Docker. It is untried and says nothing about Compose; the listed config never falls back to it.
- **BFF health check:** it uses `/health/live`, the only probe the BFF has now.

**Next step:** on a machine with Docker running, run the four unrun commands in the table order. Expect some fixes. The likeliest trouble spots are the image builds, the web server config, the container health checks and the control-name assertions.
