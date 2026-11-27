using Dapper;
using Npgsql;
using System.Net;
using System.Text.Json;

namespace LocalEnvironment;

// Synthetic data and HTTP checks run only in the guarded, disposable local harness.
static class LeagueReadChecks
{
    public static Task Seed(NpgsqlConnection db) => db.ExecuteAsync("""
        INSERT INTO leagues(id,name,org_id,start_date,end_date,game,active) VALUES
        (900023,'Local Multi-game League',900011,'2026-11-27','2026-12-27',33945,true),
        (900024,'Local Undated League',NULL,NULL,NULL,NULL,false) ON CONFLICT DO NOTHING;
        INSERT INTO players(id,player_name) VALUES(900601,'Local Ace'),(900602,'Local Rival') ON CONFLICT DO NOTHING;
        INSERT INTO player_leagues(player_id,league_id,player_name,current_score,score_change) VALUES
        (900601,900023,'Local Ace',0,12),(900602,900023,'Local Rival',0,0) ON CONFLICT DO NOTHING;
        INSERT INTO addresses(id,address) VALUES(900610,'Synthetic league venue') ON CONFLICT DO NOTHING;
        INSERT INTO events(id,event_name,address_id,link_id,start_time,end_time) VALUES
        (900610,'Local League Major',900610,900610,'2026-11-27 12:00:00','2026-11-29 12:00:00') ON CONFLICT DO NOTHING;
        INSERT INTO tournament_links(id,url_slug,game_id,event_link,entrants_num,start_time,last_updated) VALUES
        (900611,'tournament/local-league/event/strive-one',33945,900610,0,'2026-11-28 02:00:00+00','2026-11-27 15:00:00+00'),
        (900612,'tournament/local-league/event/strive-two',33945,900610,16,'2026-11-28 04:00:00+00',NULL),
        (900613,'tournament/local-league/event/strive-three',33945,900610,16,NULL,NULL),
        (900614,'tournament/local-league/event/strive-four',33945,900610,16,NULL,NULL),
        (900615,NULL,43868,900610,16,NULL,NULL) ON CONFLICT DO NOTHING;
        INSERT INTO tournament_leagues(tournament_id,league_id,last_updated)
        SELECT id,900023,CURRENT_TIMESTAMP FROM tournament_links WHERE id BETWEEN 900611 AND 900615 ON CONFLICT DO NOTHING;
        INSERT INTO standings(entrant_id,player_id,tournament_link,placement,entrants_num,gained_points,last_updated) VALUES
        (900611,900601,900611,1,16,90,'2026-11-27 15:00:00'),
        (900612,900601,900612,2,16,70,'2026-11-27 15:00:00'),
        (900613,900601,900613,3,16,50,NULL),
        (900614,900601,900614,4,16,30,NULL),
        (900615,900601,900615,1,16,700,NULL),
        (900616,900602,900611,1,16,210,'2026-11-27 15:00:00') ON CONFLICT DO NOTHING;
        """);

    public static async Task Run(HttpClient client)
    {
        void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
        async Task<JsonElement[]> Rows(string path)
        {
            using var response = await client.GetAsync("/api/leagues/" + path);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.EnumerateArray().Select(row => row.Clone()).ToArray();
        }
        var league = (await Rows("GetLeaguesByLeagueIds?leagueIds=900023")).Single();
        Check(league.GetProperty("startDate").GetString()!.StartsWith("2026-11-27"), "League calendar date changed");
        var undated = (await Rows("GetLeaguesByLeagueIds?leagueIds=900024")).Single();
        Check(undated.GetProperty("startDate").ValueKind == JsonValueKind.Null && undated.GetProperty("game").GetInt32() == 0,
            "Nullable league metadata was not preserved");
        var schedule = await Rows("GetLeagueTournamentSchedule?leagueIds=900023");
        Check(schedule.Length == 5, "Schedule dropped tournaments");
        var first = schedule.Single(row => row.GetProperty("tournamentLinkId").GetInt32() == 900611);
        Check(DateTimeOffset.Parse(first.GetProperty("startTime").GetString()!) == DateTimeOffset.Parse("2026-11-28T02:00:00Z"),
            "Schedule used parent event time instead of bracket time");
        Check(first.GetProperty("entrantsNum").GetInt32() == 0 && first.GetProperty("viewershipUrls").ValueKind == JsonValueKind.Array,
            "Schedule zero/array wire fields changed");
        var unknown = schedule.Single(row => row.GetProperty("tournamentLinkId").GetInt32() == 900615);
        Check(unknown.GetProperty("startTime").ValueKind == JsonValueKind.Null && unknown.GetProperty("lastUpdated").ValueKind == JsonValueKind.Null
            && unknown.GetProperty("urlSlug").ValueKind == JsonValueKind.Null, "Unknown schedule metadata was invented");
        foreach (var topN in new[] { 1, 3, 4 })
        {
            var rankings = await Rows($"GetLeaderboardResultsByLeagueId?leagueIds=900023&topN={topN}");
            var strive = rankings.Where(row => row.GetProperty("playerId").GetInt32() == 900601 && row.GetProperty("gameId").GetInt32() == 33945).ToArray();
            Check(strive.Length == topN, "Scoring-result limit was ignored");
            Check(strive.Sum(row => row.GetProperty("gainedPoints").GetInt32()) == (topN == 1 ? 90 : topN == 3 ? 210 : 240), "Incorrect best-result scores");
            Check(strive.All(row => row.GetProperty("scoreChange").GetInt32() == 12 && row.TryGetProperty("urlSlug", out _)), "Ranking wire field names changed");
            Check(rankings.Single(row => row.GetProperty("gameId").GetInt32() == 43868).GetProperty("lastUpdated").ValueKind == JsonValueKind.Null,
                "Nullable ranking time failed");
        }
        Check((await Rows("GetLeaderboardResultsByLeagueId?leagueIds=900023")).Length == 5, "Default best-three limit changed");
        Check((await Rows("GetLeagueTournamentSchedule?leagueIds=900024")).Length == 0, "Empty schedule contract changed");
        foreach (var path in new[] { "GetLeagueTournamentSchedule", "GetLeagueTournamentSchedule?leagueIds=-1",
            "GetLeaderboardResultsByLeagueId?leagueIds=900023&topN=0", "GetLeaderboardResultsByLeagueId?leagueIds=900023&topN=101" })
            Check((await client.GetAsync("/api/leagues/" + path)).StatusCode == HttpStatusCode.BadRequest, "Invalid league query accepted: " + path);
        Console.WriteLine("PASS league date-only metadata, bracket timestamps/nulls, ranking DTO fields, best-N per-game results and invalid query checks.");
    }
}
