# Private tournament review

The [local command](../scripts/Review-TournamentLeads.cjs) turns organizer-supplied
bracket facts into a private v1 JSON file for Junes review. Each source starts
disabled. No requests leave the machine. Nothing is written to the catalog,
player queue, standings, schedule or public site. A review file grants no
playback, polling or promotion rights, including when a Start.gg link exists.

## Try the synthetic example

Use Node.js 22 or later from the Backend feature worktree. The following
PowerShell example uses two references to the same synthetic singles bracket.
The sample permission references have no authority for real data.

```powershell
$folder = '.local-e2e/tournament-leads'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
if (Test-Path -LiteralPath "$folder/example.json") { throw 'Use an unused example filename.' }
Copy-Item -LiteralPath tests/fixtures/tournament-leads-input-v1.json -Destination "$folder/example.json"
node scripts/Review-TournamentLeads.cjs --input example.json --output review-v1.json --enable tonamel --enable taiyoro
node tests/Test-TournamentLeads.cjs
```

Use new filenames for each pass. Compare the resulting JSON with the
[expected snapshot](../tests/fixtures/tournament-leads-v1.json). For a real
review, prepare your own [input ledger](../tests/fixtures/tournament-leads-input-v1.json)
under the same Git-ignored directory. Keep it and the output private and
outside any published application directory. The CLI accepts simple JSON
filenames only. It refuses linked input files and existing outputs. Its
summary contains counts only. The two other switches are `--enable challonge`
and `--enable soop`. A disabled source blocks the entire batch.

## What the operator verifies

1. Confirm permission to use the supplied facts and share them with Junes
   for local review. Keep the organizer evidence separately. Put an opaque
   `permissionRef`, `validFrom` and exclusive `validUntil` on each exact
   source, event, bracket and URL in `permissions`. The command checks the
   attestation and interval. It cannot independently authenticate the organizer.
   Do not input tokens, contact information, account data, notes or player lists.
2. Add one entry to `records` for each reviewed decision. Use an opaque
   `reviewRef` pointing to private review evidence, a stable `review:` key,
   revision 1 and state `reviewOnly`. Identify a bracket within its edition
   with a stable case-sensitive `bracketId`. One notice can describe several
   qualifying days. Give each a separate bracket key. A meetup total, capacity
   or finals count does not establish bracket participation. V1 has no count field.
3. Put matching links in one `references` array only after confirming that
   they identify the same bracket. Preserve distinct siblings even for one
   game on one day. Title, language, date, organizer and broadcaster alone
   cannot establish identity. A source, event and bracket tuple can belong
   to only one candidate, including earlier revisions and withdrawals.
4. Verify the game against the [eight channels](catalog-integrity-repair.md#japan-and-south-korea-venue-discovery).
   Use `offline` plus venue country `JP` or `KR`, `online` plus a reviewed
   competition scope or null, or `unknown` with both geography fields null.
   An online bracket has null venue country. Scope is one of `JP`, `KR`,
   `OCE`, `JP+KR`, `JP+OCE`, `KR+OCE` and `JP+KR+OCE`. Never infer scope
   from grouping, a country of residence or a stream account. Keep organizer
   and broadcaster origins in the separate review evidence.
5. Record exact scheduled bracket bounds and the observation instant in UTC
   using `yyyy-MM-ddTHH:mm:ssZ`. Verify the original zone, calendar date and
   overnight rollover first. Keep unclear dates out of the input. The bounds
   establish neither live hours nor completion. Preserve the native title,
   normalized to NFC, up to 200 UTF-16 units. A private title does not become
   replay metadata. Omit `startgg` unless the actual parent and child were
   independently confirmed for this game. The optional object contains only
   positive 32-bit integers `tournamentId` and `bracketId`. Never manufacture IDs.

## Reference forms

| Source | Canonical HTTPS location | Case-sensitive eventId |
| --- | --- | --- |
| tonamel | `tonamel.com/competition/{id}` | Competition ID |
| taiyoro | `taiyoro.gg/{en or ja}/e/{id}/schedule` | Event ID without locale |
| challonge | `challonge.com/{slug}` or `{community}.challonge.com/{slug}` | Slug or `community/slug` with lowercase community |
| soop | `www.sooplive.com/station/{station}/post/{postId}` | Positive decimal post ID, with exact lowercase station in the permission URL |

Supply full HTTPS links. No credentials, query, fragment, redirects or
unofficial endpoints are used. The parser checks the supported URL shapes
and identifiers offline. It cannot verify remote content. The documented
[Challonge tournament response](https://challonge.apidog.io/get-tournament-23619741e0)
alone does not establish the [authorized user or community scope](https://challonge.apidog.io/resource-scoping-1730219m0).
The same explicit permission process applies to Challonge. There is no API
client, subscription, scraping, Liquipedia input or automated source discovery.

## Corrections and withdrawals

Keep the complete ledger. Copy the last input to a new file, preserve prior
records in order, and append a complete new revision with the next integer,
a later observation, the same game and at least one common reference. Use
`withdrawn` to record an explicit withdrawal. Keep the reference evidence.
Reinstatement requires another reviewed revision. Use the prior **input** for
the prefix check. The tool has no independent database of earlier decisions.

```powershell
node scripts/Review-TournamentLeads.cjs --previous example.json --input revised.json --output review-v2.json --enable tonamel --enable taiyoro
```

Review the results before handing off the new file. Stop if permission
expires or is revoked. Do not continue to use earlier outputs after rights
expire. A missing row or failed invocation cannot cancel a tournament.
A valid result contains only `schemaVersion: 1` and the latest `candidates`
sorted by ID. Review and permission references stay with the private ledger.
Junes must independently enable the relevant sources for its local reader.
Enable each source once. To exercise the offline reader with the synthetic
output, follow `docs/tournament-lead-review.md` in the Junes feature worktree.
The reader checks one file at a time. Only the Backend ledger can establish
which revision is current.

Input is limited to 4 MiB, 4,096 records and 4,096 permissions. Output is
limited to 1 MiB, 256 candidates and 1–8 references per candidate. IDs and
review tokens use 1–64 ASCII letters, digits, underscores or hyphens, with
the community exception above. The suffix of the candidate key starts with
a lowercase letter or digit and uses lowercase tokens. Timestamps span
2000–2099. Ambiguous keys, skipped revisions, conflicts and incomplete data
reject the batch. Run the [synthetic checks](../tests/Test-TournamentLeads.cjs)
before using a changed producer or handoff format.
