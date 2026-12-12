# Private library release operations

Status, December 5, 2026 Eastern: the three **`1.0.0-rc.1`** packages are published
and promoted to the private Prerelease view. Hosted publisher, reader and negative-access
checks passed. The temporary test identity was removed. See the release record below.

## Existing artifact repository

| Resource | Verified value |
| --- | --- |
| Organization / private project | `BattleLedger` / `Sengoku` |
| Project ID | `73677eed-fd27-4b1d-af0b-6610ed89410f` |
| Feed / ID | `sengoku-private` / `ac1f8a73-56c5-485d-bfb9-601256cb09b7` |
| NuGet v3 URL | `https://pkgs.dev.azure.com/BattleLedger/Sengoku/_packaging/sengoku-private/nuget/v3/index.json` |
| Entra tenant | `22d4bb2e-1538-4fc1-a991-586254084c2e` |
| Reader client / service principal | `cbdf196b-c11c-4e0c-ab99-a1704a288e08` / `fa10ba3e-1435-4785-af26-e4768712b6b5` |
| Publisher client / service principal | `b33c99fb-812f-4eac-b0ee-20c6a146116e` / `9fed3f68-e276-44f6-a38d-7178a770f575` |
| Azure DevOps reader / publisher identity | `5e946633-f4b2-6a90-95b4-2b6fc0f0df03` / `55ddc94a-4d13-65a4-a7e0-bd1a019e1c8a` |

Read-back confirmed: reader role for `sengoku_admin`, Contributor for
`sengoku-packages-publisher`, Owners only for the designated administrator and Project
Collection Administrators, no role for Project Collection Valid Users, and private
Local/Prerelease/Release views. The feed was empty, including the deleted-version
inventory, when the proposed IDs/version were checked.

Exact issuer `https://token.actions.githubusercontent.com`, audience
`api://AzureADTokenExchange`, and subjects were read back from Entra:

- Publisher: `repo:KDotIV/Sengoku-Backend:ref:refs/heads/master`.
- Reader: `repo:KDotIV@11451196/Sengoku-Junes@1485330822:ref:refs/heads/main`.
- Reader additionally trusts `repo:KDotIV/Sengoku-Backend:ref:refs/heads/master` for
  private database artifact integration checks, approved and read back December 6, 2026.
  The Reader role and existing Junes binding are retained. Backend repository variable
  `LOCAL_DATABASE_READER_CLIENT_ID` points to this Reader; uploads use the Publisher.

Junes uses immutable repository/owner IDs; Backend currently uses its existing legacy
subject. Do not add an environment to either job without deliberately updating trust:
environment jobs emit a different subject. The existing Junes
[connectivity run](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47601848673)
proved reader OIDC/feed-index access, not an actual package restore.

## Automatic publication after deployment

`Publish private libraries` listens for completion of **API QA-Deploy** and
**Dispatcher QA-Deploy** on `master`. Either completion wakes the gate; publication
requires successful runs of **both workflows for the same exact commit**. The gate
checks the real repository IDs, workflow paths, master branch, allowed push/manual
events, latest run and attempt, deploy job, configuration preflight, deployment step,
and explicit revision/readiness step. Missing, failed, cancelled, skipped, stale or
incomplete evidence prevents publication. A pending sibling is a documented skip;
its later completion triggers another check. API failures fail closed.

The gate uses read-only GitHub permissions and trusted workflow code before selecting
source. Validation and packaging check out the verified deployment SHA, even if
`master` has since advanced. The publisher rechecks the latest deployment attempts
before login and again before using the feed identity. Existing Entra trust remains
restricted to Backend `master`; no fork, pull-request or feature-branch publisher
binding is added.

Automatic versions have the form
`<major.minor.patch>-ci.<UTC-commit-Unix-seconds>.g<full-commit-SHA>`, for example
`1.0.0-ci.1796530226.gbd9940b01204cb58e26a20c8bee9505e4f0353b1`.
The base comes from `build/LibraryPackages.props` at that commit. Both completion
events and all retries derive the same version; different commits remain distinct
even when their timestamps match. These are development prereleases, not stable
releases or automatic upgrades of the existing `1.0.0-rc.1` consumer pins.

Both packaging jobs resolve and log the SDK from the deployed revision's repository
root. With the current [global.json](../global.json), `latestPatch` permits stable
10.0.4xx SDKs starting at 10.0.404, including 10.0.405. Earlier patches, other
feature bands and previews fail before packing. Disabling roll-forward requires
the exact configured SDK.

The pack step explicitly sets NuGet `DeterministicTimestamp` to the source commit's
Unix timestamp and validates every ZIP entry timestamp. The .NET 10 SDK otherwise
retains variable ZIP timestamps even with deterministic assemblies. When diagnosing a
checksum conflict on retry, compare the logged SDK versions from the original and
retry builds before investigating other inputs.

Publication is serialized per commit and per package version. The feed's immutable
versions are the final collision boundary. Before uploading any package, the script
checks all three IDs and downloads every existing matching version to compare its
SHA-256 with the verified build. An identical complete release skips all uploads and
still runs clean restore/anonymous-denial checks. An identical partial release uploads
only missing packages in dependency order. Different bytes, deleted versions,
incomplete inventory or a server-side collision fail visibly; there is no overwrite
or `--skip-duplicate`. Uploading three packages is not a transaction. Retry a failed
publication to verify/resume it; investigate a checksum conflict instead of deleting
or replacing a version.

## Deliberate releases and verification

Manual dispatch remains available. Set an explicit new coordinated version,
`publish: true`, and release notes on `master`; **the same two-deployment readiness
gate applies**. Set `publish: false` for feature-branch validation without feed
credentials. Direct pushes and pull requests do not publish packages.

The workflow builds and runs the six regression harnesses plus release-automation
regressions without private SQL secrets, packs the three explicit libraries,
inspects contents/manifests and tests standalone consumers. The publishing job
repeats package verification on its own clean runner, installs pinned Credential
Provider 2.0.5, and uses pinned Azure Login 3.1.0 with `allow-no-subscriptions`.
It authenticates only as the publisher; no subscription role, human PAT, client
secret or persistent NuGet password is introduced.

`Publish-LibraryPackages.ps1` rejects unsupported contexts, dirty source, a checkout
different from the deployed SHA, or mismatched package source/checksums. Deployment
run IDs, attempt numbers, readiness steps, uploaded IDs and verified existing IDs are
recorded alongside package hashes. The required PR regression check exercises failure
paths, pagination, retry/version stability and duplicate/partial-release handling.

Tokens for `https://app.vssps.visualstudio.com/.default` are acquired immediately before
upload and again before clean private-feed restores. They are masked, held in process
memory, and removed before executing consumer deployment outputs. Session/MSAL caches
are disabled. The job verifies the actual Azure DevOps publisher identity, restores both
consumers from fresh caches, and checks anonymous download denial for all three packages.

Private `.nupkg` files stay in Azure Artifacts, not public GitHub Actions artifacts.
Only release notes, source commit, deployment gate evidence, package SHA-256/dependency
manifests, locks, and sanitized acceptance JSON are retained as Actions evidence. Package publication does
not invoke Backend deployment workflows or update any consumer references/lock files.
Automatic packages are immediately available through the private base feed (Local view);
reader acceptance and promotion to Prerelease/Release remain separate. Merging a source
change still follows the repository's existing application CI/deployment rules.

## Reader and negative-access release gates

After initial publication, run the consumer checks from the approved Junes `main`
workflow using its reader identity. Copy the reviewed `tests/PackageConsumers` fixtures
and `tests/Test-LibraryPackages.ps1` (and pinned `global.json`) from the exact recorded
Backend source commit into the verification checkout. Install the pinned credential
provider, put its tool directory on PATH, exchange Junes OIDC with its configured
reader, verify Azure DevOps identity `5e946633-f4b2-6a90-95b4-2b6fc0f0df03`, then:

```powershell
# Token JSON is supplied in memory by the federated reader job, never by a committed file.
./tests/Test-LibraryPackages.ps1 -Version 1.0.0-rc.1 `
  -PackageSource 'https://pkgs.dev.azure.com/BattleLedger/Sengoku/_packaging/sengoku-private/nuget/v3/index.json' `
  -EvidenceDirectory artifacts/reader-evidence
```

Keep `id-token: write` limited to trusted jobs. Do not run arbitrary pull-request code
with reader/publisher credentials. Pin the Backend source commit used for verification.
Junes has no application project yet: do not invent one or add both library references
just to satisfy packaging. When its catalog adapter is implemented, choose only the
needed package, pin the approved release, commit its lock file, and use locked restore.

## Completed first release — December 5, 2026 Eastern

All three packages are published at **`1.0.0-rc.1`** from Backend source
`d15ea5995146e62b78d7934a23fb457f502a0c74` and promoted to the **private Prerelease view**.
The publisher and reader downloaded identical package bytes; SHA-256 values below
were compared across the two hosted runners. Local, Prerelease and Release views
remain private. Those acceptance runs retained the Reader and Publisher roles/bindings.
The later approved Backend Reader federation is recorded above.

| Package | SHA-256 |
| --- | --- |
| `Sengoku.Observability` | `568063f07ef6f7bce8090bd73671035481357aba9b06d6072af2444a2223f007` |
| `SengokuProvider.Library` | `6ad40866b9f73dfff7b5352736ecedd4f5eac4b30d5a3f18ea3d43e6c6b67279` |
| `SengokuDispatcher.Library` | `ad7400809558a1285fb7722e63ce524d1c8c8844e336fdde93e6b5e062535bc3` |

| Acceptance check | Observed result |
| --- | --- |
| Publisher federation and release | [Backend run 47605342780](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47605342780) passed: six regression harnesses, package inspection, clean consumers, upload and fresh private-feed restore. |
| Reader restore and runtime separation | [Junes run 47606107242](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47606107242) passed: fresh isolated Provider and Dispatcher restores, internal dependency graph, locked restore, publish and minimal host startup with feed credentials removed. No unintended hosted workers started. |
| Anonymous downloads | Actual requests for all three packages returned HTTP 401. |
| Reader publish | Real Reader upload was denied with HTTP 403; a duplicate-version conflict was not accepted as proof. |
| Unrelated identity | [Initial denial](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47605873438): authenticated temporary identity, project-view permission only, package GET HTTP 403. |
| Temporary Reader grant | [Granted access](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47605989042): fresh federation and uncached package GET HTTP 200. |
| Revoked access | [Revocation check](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47606104779): new hosted runner/token and uncached package GET HTTP 403 after the grant was removed. |
| Wrong repository and subject | Junes attempting publisher federation, and [non-main Junes attempting reader federation](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47606109661), both returned HTTP 401 / AADSTS700213 with no access token. |
| Cleanup | Temporary application, federation, service principal, Azure DevOps enrollment and project permission removed; no probe feed grant remains. Read-back verified 2026-12-06T04:03:57.5619732+00:00. |
| Independent release | Package workflow contains no application deployment or consumer-upgrade step. Backend QA remains on the separately deployed reviewed source; Junes still has no application host to deploy. |

Temporary test identity: client `206b2465-845c-4740-a539-48f7940a1fa2`, service
principal `0d5db22c-a74c-4147-986e-4e32476bf776`, Azure DevOps identity
`95abae13-2e66-6974-bf13-477f782e39ca`. These identifiers describe the **removed**
probe and must not be reused as configuration. The real reader identity is
`5e946633-f4b2-6a90-95b4-2b6fc0f0df03`; publisher is
`55ddc94a-4d13-65a4-a7e0-bd1a019e1c8a`.

Hosted run artifacts retain sanitized manifests, dependency lock files, test results
and release notes for 90 days. Private `.nupkg` files remain only in Azure Artifacts.
The checksums and run links above are the durable release record. Earlier verification
runs rejected Entra's HTTP 401 because the test expected 400; the corrected test still
requires an exact missing-federation error and no token. The successful runs above
supersede those test-harness failures.

Junes's manual `Verify private package release` workflow defaults to the approved
`1.0.0-rc.1` and pins the Backend verification source above. Future versions require
an explicit source/version update and new acceptance evidence. Do not republish this
immutable version. Application implementation, selective adapter registration and
committed application lock files remain the next Junes work package; no application
was invented to satisfy this package handoff.

## Future promotion

After a future candidate passes the same gates, promote its three versions together
to the private Prerelease view (stable releases use Release). Read back every view
membership and retain the validating run URLs. Promotion remains separate from upload.

## References

- [Entra service principals in Azure DevOps](https://learn.microsoft.com/en-us/azure/devops/integrate/get-started/authentication/service-principal-managed-identity?view=azure-devops)
- [Feed and view permissions](https://learn.microsoft.com/en-us/azure/devops/artifacts/feeds/feed-permissions?view=azure-devops)
- [Azure Login federation and immutable subjects](https://github.com/Azure/login#immutable-subject-claims)
- [Credential Provider unattended configuration](https://github.com/microsoft/artifacts-credprovider#environment-variables)
- [NuGet version promotion API](https://learn.microsoft.com/en-us/rest/api/azure/devops/artifactspackagetypes/nuget/update-package-version?view=azure-devops-rest-7.1)
