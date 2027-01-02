# Junes bracket catalog v1

The seven-day Watch Guide Worker can resolve a known Start.gg tournament to its
individual game events, including older recordings and multiple brackets for
one game. Backend owns the read contract. Junes owns exact media matching,
online competition rules, broadcast evidence, corrections to its schedule and
playback rotation across 3 PM. See the [Junes planning handoff](https://github.com/KDotIV/Sengoku-Junes/blob/dbbd500/docs/watch-guide-week.md#backend-data-handoff).

**Release status on December 27, 2026.** The [pinned 024 dataset](local-database-artifacts.md#hosted-snapshot-from-3a54ce3)
from `3a54ce3` includes the Backend 008 function. The local Docker restore
returned the expected Granblue and both SNK Sundays brackets before and
after restart. The [v19 policy](local-database-artifacts.md#junes-024-snapshot-policy)
clears the broadcast roster, late registration keys, prior usage,
live windows, backup assignments, Twitch category evidence, private controls,
audit history, schedule adjustments, bracket polling, bracket history
and archive exclusions. Snapshot serve mode
reapplies the packaged migration. The catalog supplies bracket evidence only.
The [exclusive live contract](https://github.com/KDotIV/Sengoku-Junes/blob/85aeb82/docs/watch-guide-replay-handoff.md#exclusive-playback-contract-from-migration-014)
requires Junes 014. A stored stream link or scheduled start cannot authorize
playback, replace a locked owner or shorten standby.

The [QA grants and runtime check](#qa-verification-on-december-13) passed
on Junes 010. Do not repeat the installation on this database.

## Worker read

Use the Worker's existing read-only catalog connection. Deduplicate parent IDs,
send 1–250 positive IDs in one one-dimensional PostgreSQL `bigint[]` parameter
and use a bounded command timeout. The function reads stored rows only.

```sql
SELECT tournament_id, bracket_id, game_id, edition_id,
       is_online, venue_country, online_region, status,
       bracket_completed_at, tournament_completed_at, observed_at,
       bracket_starts_at, tournament_starts_at, tournament_ends_at, venue_state
FROM public.junes_bracket_catalog_v1(p_parent_ids => @Parents)
ORDER BY tournament_id, bracket_id
LIMIT 8193;
```

The function rejects malformed input with SQLSTATE `22023`. A batch larger
than 8,192 results raises `54000` before any rows are returned. Split by parent
and retry smaller batches. Hold a single oversized parent for review. Never
commit truncated results. A missing parent, a positive ID beyond the current
storage range or a parent without children may return no rows.

| Field | PostgreSQL type | Meaning |
| --- | --- | --- |
| `tournament_id` | `bigint` | Required Start.gg parent tournament ID. |
| `bracket_id` | `bigint` | Required Start.gg child event ID. A phase, set or calendar entry cannot supply this ID. |
| `game_id` | `integer` | Positive Start.gg game ID when known, even if absent from the local games lookup. |
| `edition_id` | `bigint` | Signed Backend edition ID when the parent has exactly one edition. |
| `is_online` | `boolean` | Child format. Current storage retains only parent format, so v1 returns null. |
| `venue_country`, `venue_state` | `text` | Normalized parent venue codes. Use only with independent evidence that the child is offline. |
| `online_region` | `text` | Reserved for explicit `US` or `International` competition scope. Currently null. |
| `status` | `text` | Undated stored child hint. Recognizes `ACTIVE`, `COMPLETED` and `CANCELLED`, normalizing `CANCELED` to `CANCELLED`. Other values stay null. |
| `bracket_completed_at`, `tournament_completed_at` | `timestamptz` | Actual completion instants. Both remain null until supported by independent evidence. |
| `observed_at` | `timestamptz` | Child catalog intake clock. It does not date the status or guarantee a complete parent capture. |
| `bracket_starts_at` | `timestamptz` | Stored competition start for this child, including starts outside the parent schedule. |
| `tournament_starts_at`, `tournament_ends_at` | `timestamptz` | Scheduled parent bounds. An end requires a valid start and a strictly later end. |

Only the two identities are required. Treat every timestamp as a UTC instant.
Missing, nonfinite and sentinel clocks stay null. Planned competition times
cannot establish live coverage, the last set or the moment a recording expires.

### Handling unknowns and corrections

- Read exact-ID conflict checks, parent markers and the projection in the same
  short read-only repeatable-read transaction. Release the connection before
  provider calls. Keep every sibling. Without an exact child match, two brackets
  for the same game remain ambiguous. A missing game is unknown.
- Venue evidence requires recorded offline play, a positive address reference
  and a recognized parent country code. The [UN country and area codes](https://unstats.un.org/unsd/methodology/m49/overview/)
  and [TW](https://www.iso.org/obp/ui/#iso:code:3166:TW) supply the alpha-2
  allowlist. US states, DC and US postal territories use [postal abbreviations](https://pe.usps.com/text/pub28/28apb.htm).
  A hybrid's venue says nothing about an individual child's format.
  `public.regions` holds search origins, including city lookups and fallback
  coordinates. It has no tournament foreign key or coverage polygons. Leave
  competition geography unknown until Junes has a reviewed rule or explicit source.
- Re-read the same IDs for current values. The function does not emit change
  events or tombstones. Absence cannot cancel or remove a program. Bootstrap can
  write a state independently of normal intake. Recheck even a stored cancellation
  against current exact-child evidence before excluding a recording. A later
  reinstatement or a late set can invalidate an earlier observation.
- There is no date cutoff on retained rows. Scheduled Backend discovery starts
  two UTC dates back and looks 14 days forward. A historical query cannot prove
  that every tournament in the previous 14 days was captured. Do not advance a
  playback window merely because a query ran or a scheduled end passed.

## Activation and checks

1. Check the Junes schema version before using these instructions. The installer
   and grants-only script target Junes 010. V9 accepts the reviewed Junes 010
   schema with or without Backend 008. V8 rejects the new function.
   The [020 reader check](local-database-artifacts.md#junes-020-snapshot-policy)
   confirmed that QA retained the required snapshot access after the
   Twitch category update. Skip the earlier grant scripts. Keep catalog
   and polling execution rights separate from the snapshot login.
2. On QA PostgreSQL 16, open a new pgAdmin Query Tool connected directly to
   `qa` as the owner who installed 008. For the existing function run the entire
   private `01-grant-existing-008.sql`. It validates the signature, owner, body,
   security settings and baseline permissions before granting the catalog
   group the required reads and execution in one transaction. Expect
   `PASS - existing 008 catalog reader grants verified` and a successful commit.
   On error run `ROLLBACK;` and investigate. For a future clean install use
   `01-apply-008-and-grant.sql` instead, which includes the function definition.
3. Open a separate direct connection to `qa` as `junes_catalog_runtime_qa`.
   Run all of `02-verify-008-runtime.sql` without switching roles. It probes
   a real linked parent and checks effective permissions. Expect
   `PASS - read-only bracket catalog runtime verified`. The final rollback
   closes only the read-only check. A failed check does not undo step 2.
4. Check `to_regprocedure('public.junes_bracket_catalog_v1(bigint[])')`.
   The legacy reader can continue while the contract is absent. A conflicting
   signature, denied access, timeout or failed read must surface as an error.
   Preserve the last good result. Coordinate consumer rollback before removing
   execution rights or the function.

The function is `STABLE SECURITY INVOKER` with a fixed search path. The catalog
group retains its edition-view grant and existing child identity columns.
Additional permissions are function execution, child start, intake time and
stored state, and parent link, schedule, offline flag, address reference, country
and state. The Junes API and Worker write roles receive no grants. No write
access, address text, player details or region table access is needed.

The [database integration tests](../tests/LocalEnvironment/JunesBracketCatalogChecks.cs)
run on a disposable database with 008 installed. The earlier package explicitly
skips these tests when 008 is absent. Use the [local test guide](local-testing.md)
and check for the Junes catalog pass line. Never run fixture seeds on the persistent
snapshot.

## QA verification on December 13

The bare migration left the reader without execution rights at 19:17 UTC.
The owner ran `01-grant-existing-008.sql` and reported that the direct
`junes_catalog_runtime_qa` probe passed. Two read-only checks followed while
QA was on Junes 010.

- At 19:21:30 UTC Junes verified the signature and effective catalog privileges.
  A query under the migration login returned exactly one match for parent
  `983645`, bracket `1774239` and game `48548`.
- At 19:21:55 UTC Backend used the QA snapshot reader to check PostgreSQL
  metadata. The function body matched the reviewed digest. The catalog group
  and runtime login had execution rights and exactly the 13 expected source
  columns. The login could read the edition view and had no write privileges
  on the three relations or execution grant option. The API and Worker write
  roles could not execute the function.

Junes reported that Worker `bcdea58` refreshed all eight projections on QA
by 19:29:27 UTC after migration 011. Snapshot reader access is a separate
[Backend rollout](local-database-artifacts.md#junes-011-snapshot-policy).

## Local acceptance on December 13

- The downloaded package passed a fresh restore of the sanitized `5dcef4c` snapshot.
  A comparison of positive, linked IDs returned 55,345 distinct children across
  21,971 parents in 88 batches. This measures retained rows only. The sanitizer
  clears venue and lifecycle details, so synthetic fixtures cover those fields.
- A copy of the Junes working-tree reader resolved 58 historical examples with
  multiple brackets per game. It distinguished exact matches, ambiguous siblings,
  missing records and cross-parent conflicts. The legacy path worked before
  installation. Denied execution and a revoked column both failed the read.
  Restoring the grant recovered it.
- The installer and reader checks passed on isolated PostgreSQL 16.15 with
  synthetic records. The equivalent grant checks also passed against a local
  PostgreSQL 18 restore. The QA installer itself rejects the wrong major version.
  Forced failure rolled back the function and grants together. The v9 rehearsal
  rejected a changed security mode, an unknown schema version and a disabled
  withdrawal trigger.
