### H3. The BFF can permanently skip recorder gaps and claim complete coverage

**Location:** `examples/Moav.Examples.Bff/Records/Collector.cs:49–59,72–87`, `examples/Moav.Examples.Bff/Records/RecordStore.cs:155–158`

The collector advances `ReceivedThrough` to the newest recovered report and commits that checkpoint before checking coverage. It then checks only the interval starting at that newly advanced timestamp.

Suppose the previous checkpoint covers 10:00, recording fails between 10:01 and 10:02, and the next successful poll retrieves a report from 10:03. The collector checks coverage from 10:03 onward. The earlier loss disappears from consideration permanently.

A crash between checkpoint commit and coverage inspection creates the same problem. Additionally, `Continuity.Unknown` with no explicit gaps can become `CollectionCoverage.Complete`.

The fake at `tests/Moav.Examples.Bff.Tests/Fakes/FakeHistory.cs:47,55–59` ignores the requested interval and returns every configured gap, concealing this defect.

**Minimal fix:** Persist a separate verified coverage boundary. Check from the previous boundary, commit coverage evidence alongside progress, and retain an unknown or pending state until continuity is established. Make the fake respect query intervals and test a gap followed by a successful report in the same poll.

### H6. M6 packaging and isolated examples are absent from CI and the exit gate is unfinished

**Location:** `.github/workflows/ci.yml:27–51`, `scripts/verify.sh:14–24`, `scripts/workspaces.mjs:13–18`, `.agents/TASKS.json:3358–3402`

CI runs normal solution and workspace verification plus the existing smoke command. The BFF project and its tests receive solution coverage, but the standalone examples and M6 packaging workflow do not.

The following checks are missing from CI execution:

- `scripts/pack-m6.mjs` and packed-artifact verification.
- `scripts/m6-package-smoke.mjs`, including its isolation-negative suite.
- Installed-package Chromium consumption.
- `scripts/m6-bff-smoke.mjs`.
- Isolated Node 20 package consumption.

A broken npm export, missing NuGet dependency, uncompilable standalone example, or failing packaged browser consumer can therefore merge with green CI.

T-74 remains pending. Its unified verification wrappers and measured exit evidence are absent. `docs/implementation/requirements.md:106–111` still records pending or planned M6 requirements.

**Minimal fix:** Complete T-74 and invoke the unified gate from CI using Node 24 with Chromium installed and a separate Node 20 consumer executable. Require fresh artifacts and propagate every failed stage. Record measured results before closing M6.

### M3. The BFF suppresses changed freshness after reconnection

**Location:** `examples/Moav.Examples.Bff/Downstream/LiveSession.cs:122–147`

On recovery, the BFF announces `Live` and queries current state. Its sequence-based deduplication drops a current observation when its session and sequence equal the last delivered observation.

During an outage, a previously good measurement can become stale without receiving a new sequence. The downstream consumer receives the restored live connection state but retains its previous good reading indefinitely.

Freshness is computed independently of sequence in `src/Moav.Application/Live/LiveState.cs:632–639`.

**Minimal fix:** Re-emit recovered current state when freshness or quality changes, even at the same sequence. Retain sequence deduplication for overlapping live batches.

### M4. The BFF retries permanently incompatible gateways indefinitely

**Location:** `examples/Moav.Examples.Bff/Hosting/BackgroundServices.cs:35–37,57`, `src/Moav.Client/CommunicationClient.cs:350–356`

The connector calls `ConnectAsync` for both disconnected and incompatible clients. Starting another attempt clears the SDK's incompatible state.

An unsupported gateway API major consequently causes repeated compatibility requests at the BFF retry interval. This defeats the permanent incompatibility stop required by `docs/specification/sdk.md:20`.

**Minimal fix:** Automatically reconnect only disconnected clients. Preserve incompatibility until explicit reset or configuration change. Test that compatibility request counts stop increasing.

### M7. Packaging cleanup can delete unrelated package artifacts

**Location:** `scripts/pack-m6.mjs:94–98`

The cleanup expression deletes every `Moav.*.nupkg` in the supplied output directory, although this command owns only four NuGet package IDs.

Running the packer against a shared local feed containing `Moav.CustomProvider.0.1.0.nupkg` deletes that unrelated package before verification begins. A subsequent build failure leaves it lost.

**Minimal fix:** Restrict cleanup to the four explicitly owned package IDs and the client tarball, or use a new dedicated staging directory and replace only verified outputs.


Notes: for H6, add the M6 packaging and isolated-example checks to CI here; the exit evidence is a later task (T-74). For M4, fix it inside the BFF (src/Moav.Client belongs to a parallel task).
