# Private library release operations

Status, December 5, 2026 Eastern: the private feed and identities already exist.
The three `1.0.0-rc.1` packages build and pass content inspection and independent
consumer startup tests locally. **No package has been published by this change.**
The new workflow is on a feature branch; existing federation permits publishing only
from reviewed Backend `master`. No federation or feed grants were broadened.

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

Junes uses immutable repository/owner IDs; Backend currently uses its existing legacy
subject. Do not add an environment to either job without deliberately updating trust:
environment jobs emit a different subject. The existing Junes
[connectivity run](https://github.com/KDotIV/Sengoku-Junes/actions/runs/47601848673)
proved reader OIDC/feed-index access, not an actual package restore.

## Deliberate release

After review/merge, dispatch **Publish private libraries** on `master`, version
`1.0.0-rc.1`, `publish: true`, with release notes. Dispatch with `publish: false` to
validate only. Nothing is published on pushes or pull requests. The existing required
`Regression and security boundaries` PR job also verifies package contents/consumers.

The workflow builds and runs six regression harnesses without private SQL secrets,
packs the three explicit libraries, inspects contents/manifests and tests standalone
consumers. The publishing job repeats package verification on its own clean runner,
installs pinned Credential Provider 2.0.5, and uses pinned Azure Login 3.1.0 with
`allow-no-subscriptions`. It authenticates only as the publisher; no subscription role,
human PAT, client secret or persistent NuGet password is introduced.

`Publish-LibraryPackages.ps1` refuses local/other-repository/other-branch/non-dispatch
execution, dirty source, mismatched source commits/checksums, and existing immutable
versions. It preflights every package, then uploads Observability → Provider → Dispatcher
without `--skip-duplicate`. If a later upload fails, report the partial release and
choose a new coordinated version; do not overwrite, hide collisions or assume package
publication is transactional.

Tokens for `https://app.vssps.visualstudio.com/.default` are acquired immediately before
upload and again before clean private-feed restores. They are masked, held in process
memory, and removed before executing consumer deployment outputs. Session/MSAL caches
are disabled. The job verifies the actual Azure DevOps publisher identity, restores both
consumers from fresh caches, and checks anonymous download denial for all three packages.

Private `.nupkg` files stay in Azure Artifacts, not public GitHub Actions artifacts.
Only release notes, source commit, package SHA-256/dependency manifests, locks, and
sanitized acceptance JSON are retained as Actions evidence. Package publication does
not invoke Backend deployment workflows or update Junes references. Merging a source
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

Before promoting this candidate, record the following actual hosted-runner results:

| Check | Current evidence / remaining gate |
| --- | --- |
| Package contents / graph / hashes | Local validator passed; only intended DLL/README/NuGet metadata. |
| Minimal hosts / runtime credential separation | Both isolated consumers passed; no source references or unintended hosted services. |
| Reader authorized NuGet restore | Pending first publication and Junes federated reader run; feed-index success alone is insufficient. |
| Publisher upload and fresh download | Pending master workflow execution; local administrator credentials are not a substitute. |
| Anonymous package downloads | Workflow enforces 401/403 for each package after publication; existing feed-index denial is separate evidence. |
| Reader attempts publish | Pending real reader token and a valid package upload request; require authorization denial, not a duplicate-version error. |
| Unrelated identity | Pending authenticated identity with no feed/view grant, fresh caches and a real package request. |
| Wrong repository / subject | Exact bindings read back; pending attempted token exchanges from a nonmatching GitHub context. |
| Revoked access | Pending coordinated temporary test grant/revocation, fresh token/cache and propagation check; do not revoke an active consumer casually. |
| Independent deployment | Workflow has no host deploy or consumer-upgrade step; no deployment performed. |

After these gates pass, promote the three versions together to the private Prerelease
view (stable releases use Release). Use the Azure Artifacts UI or authenticated
`PATCH .../Sengoku/_apis/packaging/feeds/sengoku-private/nuget/packages/{id}/versions/{version}?api-version=7.1`
with `{"views":{"op":"add","path":"/views/-","value":"Prerelease"}}`.
Read back each view membership and record the validating run URLs. Promotion is
intentionally separate from upload until reader/access acceptance is available.

## References

- [Entra service principals in Azure DevOps](https://learn.microsoft.com/en-us/azure/devops/integrate/get-started/authentication/service-principal-managed-identity?view=azure-devops)
- [Feed and view permissions](https://learn.microsoft.com/en-us/azure/devops/artifacts/feeds/feed-permissions?view=azure-devops)
- [Azure Login federation and immutable subjects](https://github.com/Azure/login#immutable-subject-claims)
- [Credential Provider unattended configuration](https://github.com/microsoft/artifacts-credprovider#environment-variables)
- [NuGet version promotion API](https://learn.microsoft.com/en-us/rest/api/azure/devops/artifactspackagetypes/nuget/update-package-version?view=azure-devops-rest-7.1)
