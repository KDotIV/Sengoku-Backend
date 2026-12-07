# Read-only catalog audit query record

These diagnostics produced the counts in [the catalog audit](catalog-integrity-audit.md).
Run only against an explicitly authorized database; keep detailed output private.
The private view/function definition exports are omitted. These are diagnostic reads,
not schema definitions, migrations or repair scripts.

```sql
-- Catalog audit queries are read-only diagnostics, not schema definitions or migrations.

-- Run only against an explicitly authorized database; keep detailed output private.

BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '15s';
SET LOCAL lock_timeout = '2s';
SET LOCAL TIME ZONE 'UTC';
WITH links AS (
 SELECT t.*, e.link_id IS NOT NULL AS has_parent, e.online_tournament AS parent_online
 FROM public.tournament_links t LEFT JOIN public.events e ON e.link_id=t.event_link
), editions AS (
 SELECT e.*, EXISTS(SELECT 1 FROM public.tournament_links t WHERE t.event_link=e.link_id AND t.game_id>0)
   OR EXISTS(SELECT 1 FROM unnest(e.calendar_games) g WHERE g>0) AS has_game
 FROM public.event_feed_editions e
), recent_events AS (
 SELECT * FROM public.events ORDER BY last_updated DESC NULLS LAST, link_id DESC LIMIT 100
), recent_links AS (
 SELECT * FROM links ORDER BY last_updated DESC NULLS LAST, id DESC LIMIT 100
)
SELECT jsonb_build_object(
 'audit','catalog-integrity-v1','database',current_database(),
 'readOnly',current_setting('transaction_read_only')='on','isolation',current_setting('transaction_isolation'),
 'capturedAtUtc',statement_timestamp(),'serverVersion',current_setting('server_version'),
 'events',(SELECT jsonb_build_object(
   'rows',count(*),'missingName',count(*) FILTER(WHERE nullif(btrim(event_name),'') IS NULL),
   'missingStart',count(*) FILTER(WHERE start_time IS NULL),'epochStart',count(*) FILTER(WHERE start_time<=timestamp '1970-01-02'),
   'missingEnd',count(*) FILTER(WHERE end_time IS NULL),'endBeforeStart',count(*) FILTER(WHERE end_time<start_time),
   'missingSlug',count(*) FILTER(WHERE nullif(btrim(url_slug),'') IS NULL),
   'missingUpdated',count(*) FILTER(WHERE last_updated IS NULL),
   'online',count(*) FILTER(WHERE online_tournament IS TRUE),'offline',count(*) FILTER(WHERE online_tournament IS FALSE),
   'unknownAttendance',count(*) FILTER(WHERE online_tournament IS NULL),
   'noChildren',count(*) FILTER(WHERE NOT EXISTS(SELECT 1 FROM public.tournament_links t WHERE t.event_link=events.link_id)),
   'noValidGame',count(*) FILTER(WHERE NOT EXISTS(SELECT 1 FROM public.tournament_links t WHERE t.event_link=events.link_id AND t.game_id>0)),
   'missingAddressRow',count(*) FILTER(WHERE NOT EXISTS(SELECT 1 FROM public.addresses a WHERE a.id=events.address_id)),
   'duplicateLinkIds',count(*)-count(DISTINCT link_id)) FROM public.events),
 'links',(SELECT jsonb_build_object(
   'rows',count(*),'nullParentId',count(*) FILTER(WHERE event_link IS NULL),
   'absentParentRows',count(*) FILTER(WHERE event_link IS NOT NULL AND NOT has_parent),
   'absentParentIds',count(DISTINCT event_link) FILTER(WHERE event_link IS NOT NULL AND NOT has_parent),
   'missingGame',count(*) FILTER(WHERE game_id IS NULL OR game_id<=0),
   'missingSlug',count(*) FILTER(WHERE nullif(btrim(url_slug),'') IS NULL),
   'missingStart',count(*) FILTER(WHERE start_time IS NULL),
   'missingEnd',count(*) FILTER(WHERE end_time IS NULL),
   'missingStartggState',count(*) FILTER(WHERE nullif(btrim(startgg_state),'') IS NULL),
   'missingUpdated',count(*) FILTER(WHERE last_updated IS NULL),
   'zeroEntrants',count(*) FILTER(WHERE entrants_num=0),'negativeEntrants',count(*) FILTER(WHERE entrants_num<0),
   'missingPlayerIds',count(*) FILTER(WHERE cardinality(player_ids)=0),
   'positiveEntrantsNoPlayerIds',count(*) FILTER(WHERE entrants_num>0 AND cardinality(player_ids)=0),
   'recent24h',count(*) FILTER(WHERE last_updated>=transaction_timestamp()-interval '24 hours'),
   'recent24hMissingStart',count(*) FILTER(WHERE last_updated>=transaction_timestamp()-interval '24 hours' AND start_time IS NULL),
   'recent24hMissingParent',count(*) FILTER(WHERE last_updated>=transaction_timestamp()-interval '24 hours' AND NOT has_parent)) FROM links),
 'editions',(SELECT jsonb_build_object(
   'rows',count(*),'missingStart',count(*) FILTER(WHERE starts IS NULL),'missingGame',count(*) FILTER(WHERE NOT has_game),
   'missingStartOrGame',count(*) FILTER(WHERE starts IS NULL OR NOT has_game),
   'invalidEnd',count(*) FILTER(WHERE ends<starts),
   'overlapDec7to9',count(*) FILTER(WHERE starts<timestamp '2026-12-09' AND coalesce(ends,starts+interval '3 days')>=timestamp '2026-12-07'),
   'overlapDec7to9NoGame',count(*) FILTER(WHERE starts<timestamp '2026-12-09' AND coalesce(ends,starts+interval '3 days')>=timestamp '2026-12-07' AND NOT has_game)) FROM editions),
 'latest100Events',(SELECT jsonb_build_object('rows',count(*),'noValidGame',count(*) FILTER(WHERE NOT EXISTS(SELECT 1 FROM public.tournament_links t WHERE t.event_link=recent_events.link_id AND t.game_id>0)),
   'missingStart',count(*) FILTER(WHERE start_time IS NULL),'missingSlug',count(*) FILTER(WHERE nullif(btrim(url_slug),'') IS NULL)) FROM recent_events),
 'latest100Links',(SELECT jsonb_build_object('rows',count(*),'missingParent',count(*) FILTER(WHERE NOT has_parent),
   'missingStart',count(*) FILTER(WHERE start_time IS NULL),'missingGame',count(*) FILTER(WHERE game_id IS NULL OR game_id<=0),
   'missingPlayerIds',count(*) FILTER(WHERE cardinality(player_ids)=0),'positiveEntrantsNoPlayerIds',count(*) FILTER(WHERE entrants_num>0 AND cardinality(player_ids)=0)) FROM recent_links),
 'onlineBreakdown',(SELECT jsonb_agg(x) FROM (SELECT online_tournament AS online,count(*) AS rows,
   count(*) FILTER(WHERE nullif(btrim(addr_state),'') IS NULL) AS no_state,
   count(*) FILTER(WHERE NOT EXISTS(SELECT 1 FROM public.tournament_links t WHERE t.event_link=e.link_id AND t.game_id>0)) AS no_game,
   count(*) FILTER(WHERE start_time IS NULL) AS no_start FROM public.events e GROUP BY online_tournament) x),
 'pilot',(SELECT jsonb_build_object('parentId',980392,'gameId',33945,
   'eventRows',(SELECT count(*) FROM public.events WHERE link_id=980392),
   'childRows',(SELECT count(*) FROM public.tournament_links WHERE event_link=980392),
   'editionRows',(SELECT count(*) FROM public.event_feed_editions WHERE link_id=980392),
   'calendarRows',(SELECT count(*) FROM public.major_circuit_calendar WHERE startgg_id=980392))),
 'absentParentSample',(SELECT jsonb_agg(x) FROM (SELECT id,event_link,game_id,last_updated,start_time FROM links WHERE event_link IS NOT NULL AND NOT has_parent ORDER BY last_updated DESC NULLS LAST,id DESC LIMIT 10) x),
 'constraints',(SELECT jsonb_agg(x) FROM (SELECT conrelid::regclass::text AS relation,conname,contype,convalidated,
   pg_get_constraintdef(oid) AS definition FROM pg_constraint WHERE conrelid IN ('public.events'::regclass,'public.tournament_links'::regclass) ORDER BY conrelid,conname) x),
 'definitionHashes',jsonb_build_object('editionView',md5(pg_get_viewdef('public.event_feed_editions'::regclass)),
   'intakeFunction',(SELECT md5(pg_get_functiondef(oid)) FROM pg_proc WHERE pronamespace='public'::regnamespace AND proname='event_feed_intake_event'))
);
ROLLBACK;


-- Core counts; private view/function definition exports intentionally omitted.

BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout='15s';
SET LOCAL lock_timeout='2s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL jit=off;
WITH skeletons AS MATERIALIZED (
 SELECT * FROM public.tournament_links WHERE event_link IS NULL AND game_id IS NULL AND url_slug IS NULL AND last_updated IS NULL
)
SELECT jsonb_build_object(
 'audit','catalog-integrity-v1','database',current_database(),'readOnly',current_setting('transaction_read_only')='on',
 'isolation',current_setting('transaction_isolation'),'capturedAtUtc',statement_timestamp(),
 'skeletons',(SELECT jsonb_build_object('rows',count(*),'idMatchesParent',count(e.id),
   'mediaPopulated',count(*) FILTER(WHERE cardinality(s.socials)>0 OR cardinality(s.viewership)>0 OR s.matcherino_slug NOT IN ('','{}')))
 FROM skeletons s LEFT JOIN public.events e ON e.link_id=s.id),
 'ageBuckets',(SELECT jsonb_agg(x) FROM (SELECT CASE WHEN last_updated IS NULL THEN 'never-updated' WHEN last_updated<timestamp '2026-11-11' THEN 'before-start-field-change' ELSE 'since-start-field-change' END AS bucket,
   count(*) AS rows,count(*) FILTER(WHERE start_time IS NULL) AS missing_start FROM public.tournament_links GROUP BY 1) x),
 'pilotJunesRows',(SELECT count(*) FROM junes.edition WHERE startgg_tournament_id=980392)
);
ROLLBACK;


BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout='15s';
SET LOCAL lock_timeout='2s';
SET LOCAL TIME ZONE 'UTC';
SET LOCAL jit=off;
SET LOCAL enable_nestloop=off;
WITH skeletons AS MATERIALIZED (
 SELECT id FROM public.tournament_links WHERE event_link IS NULL AND game_id IS NULL AND url_slug IS NULL AND last_updated IS NULL
), no_children AS MATERIALIZED (
 SELECT e.* FROM public.events e LEFT JOIN (SELECT DISTINCT event_link FROM public.tournament_links WHERE game_id>0) t ON t.event_link=e.link_id WHERE t.event_link IS NULL
), edition_games AS MATERIALIZED (
 SELECT DISTINCT event_link,game_id FROM public.tournament_links WHERE game_id IN (33945,73221,107706,114292)
 UNION SELECT link_id,unnest(calendar_games) FROM public.event_feed_editions WHERE calendar_games IS NOT NULL
), game_ids AS (SELECT unnest(ARRAY[33945,73221,107706,114292]) AS id)
SELECT jsonb_build_object(
 'audit','catalog-integrity-v1','database',current_database(),'readOnly',current_setting('transaction_read_only')='on',
 'isolation',current_setting('transaction_isolation'),'capturedAtUtc',statement_timestamp(),
 'parentsWithoutGame',(SELECT jsonb_build_object('rows',count(*),'earliestStart',min(start_time),'latestStart',max(start_time),
   'updated24h',count(*) FILTER(WHERE last_updated>=transaction_timestamp()-interval '24 hours')) FROM no_children),
 'addresses',(SELECT jsonb_build_object('rows',count(*),'blank',count(*) FILTER(WHERE nullif(btrim(address),'') IS NULL),
   'blankReferenced',count(*) FILTER(WHERE nullif(btrim(address),'') IS NULL AND e.address_id IS NOT NULL),
   'unreferenced',count(*) FILTER(WHERE e.address_id IS NULL)) FROM public.addresses a LEFT JOIN (SELECT DISTINCT address_id FROM public.events) e ON e.address_id=a.id),
 'skeletonReferences',jsonb_build_object(
   'standings',(SELECT count(*) FROM public.standings r JOIN skeletons s ON s.id=r.tournament_link),
   'bracketPaths',(SELECT count(*) FROM public.bracket_paths r JOIN skeletons s ON s.id=r.tournament_link),
   'tournamentSets',(SELECT count(*) FROM public.tournament_sets r JOIN skeletons s ON s.id=r.tournament_link),
   'tournamentLeagues',(SELECT count(*) FROM public.tournament_leagues r JOIN skeletons s ON s.id=r.tournament_id),
   'organizations',(SELECT count(*) FROM public.organization_tournaments r JOIN skeletons s ON s.id=r.tournament_link)),
 'games',(SELECT jsonb_agg(jsonb_build_object('gameId',g.id,'catalogGameRows',(SELECT count(*) FROM public.games p WHERE p.id=g.id),
   'childRows',(SELECT count(*) FROM public.tournament_links t WHERE t.game_id=g.id),
   'parents',(SELECT count(*) FROM edition_games eg WHERE eg.game_id=g.id),
   'overlapDec7to9',(SELECT count(*) FROM edition_games eg JOIN public.event_feed_editions e ON e.link_id=eg.event_link
     WHERE eg.game_id=g.id AND e.starts<timestamp '2026-12-09'
     AND (CASE WHEN e.ends>e.starts THEN e.ends ELSE e.starts+interval '3 days' END)>timestamp '2026-12-07')) ORDER BY g.id) FROM game_ids g)
);
ROLLBACK;

```
