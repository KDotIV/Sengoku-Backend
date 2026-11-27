using Dapper;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SengokuProvider.Library.Models.Leagues;
using SengokuProvider.Library.Services.Leagues;

static class LeagueRegistrationChecks
{
    public static async Task Run(HttpClient client, NpgsqlConnection db, int userId, int playerId, string csrf, ILeagueRegistrationService registration)
    {
        await db.ExecuteAsync("""
            CREATE TABLE leagues(id integer PRIMARY KEY, active boolean NOT NULL, end_date date);
            CREATE TABLE player_leagues(player_id integer REFERENCES players(id), league_id integer REFERENCES leagues(id),
                player_name text, last_updated timestamp, PRIMARY KEY(player_id,league_id));
            INSERT INTO leagues VALUES(71,true,CURRENT_DATE+30),(72,false,CURRENT_DATE+30),(73,true,CURRENT_DATE-1),(74,true,CURRENT_DATE+30);
            """);
        const string path = "/api/leagues/71/registration";
        async Task<HttpResponseMessage> Join(string url = path, bool withCsrf = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = JsonContent.Create(new { playerId = 999999, playerName = "Untrusted", playerEmail = "ignored@example.test" }) };
            if (withCsrf) request.Headers.Add("X-CSRF-TOKEN", csrf);
            return await client.SendAsync(request);
        }
        using var anonymous = new HttpClient { BaseAddress = client.BaseAddress };
        Check((await anonymous.GetAsync(path)).StatusCode == HttpStatusCode.Unauthorized, "anonymous read");
        Check((await anonymous.PostAsJsonAsync(path, new {})).StatusCode == HttpStatusCode.Unauthorized, "anonymous write");
        Check((await Join(withCsrf:false)).StatusCode == HttpStatusCode.BadRequest, "CSRF required");
        Check((await Join()).StatusCode == HttpStatusCode.Forbidden, "preview alone cannot join");
        var initial = await (await client.GetAsync(path)).Content.ReadFromJsonAsync<JsonElement>();
        Check(!initial.GetProperty("registered").GetBoolean() && !initial.GetProperty("alreadyRegistered").GetBoolean(), "unregistered read");
        Check((await client.GetAsync("/api/leagues/999/registration")).StatusCode == HttpStatusCode.NotFound, "missing league read");
        await db.ExecuteAsync("""
            UPDATE users SET user_link=876630,startgg_verified_user_id=876630,startgg_verified_at=now() WHERE id=@userId;
            UPDATE players SET startgg_link=456,user_link=876630 WHERE id=@playerId;
            """, new { userId, playerId });
        var before = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM users");
        var first = await Join(); Check(first.IsSuccessStatusCode, "join succeeds");
        var result = await first.Content.ReadFromJsonAsync<JsonElement>();
        Check(result.GetProperty("playerId").GetInt32() == playerId && result.GetProperty("registered").GetBoolean(), "session identity wins");
        var repeat = await Join(); Check(repeat.IsSuccessStatusCode, "duplicate succeeds");
        Check((await repeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alreadyRegistered").GetBoolean(), "duplicate is explicit");
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM player_leagues") == 1, "single membership");
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM users") == before, "no surprise account creation");
        Check((await (await client.GetAsync(path)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("registered").GetBoolean(), "read reconciles membership");
        Check((await Join("/api/leagues/72/registration")).StatusCode == HttpStatusCode.Conflict, "inactive league");
        Check((await Join("/api/leagues/73/registration")).StatusCode == HttpStatusCode.Conflict, "expired league");
        Check((await Join("/api/leagues/999/registration")).StatusCode == HttpStatusCode.NotFound, "missing league");
        await db.ExecuteAsync("UPDATE leagues SET active=false,end_date=CURRENT_DATE-1 WHERE id=71");
        var closedRepeat = await Join();
        Check(closedRepeat.StatusCode == HttpStatusCode.OK &&
            (await closedRepeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alreadyRegistered").GetBoolean(), "existing membership succeeds after closure");
        Check((await registration.Get(71, userId, playerId + 1, default)).Status == LeagueRegistrationStatus.IdentityChanged, "stale player read");
        Check((await registration.Join(74, userId, playerId + 1, default)).Status == LeagueRegistrationStatus.IdentityChanged, "stale player cannot join");
        Check((await registration.Join(74, -1, playerId, default)).Status == LeagueRegistrationStatus.AccountNotFound, "deleted account cannot join");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await registration.Join(74, userId, playerId, cancelled.Token); throw new Exception("FAIL expected cancellation"); }
            catch (OperationCanceledException) { }
        }
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM player_leagues WHERE league_id=74") == 0, "rejected and cancelled requests do not write");
        var simultaneous = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Join("/api/leagues/74/registration")));
        try
        {
            Check(simultaneous.All(response => response.StatusCode == HttpStatusCode.OK), "concurrent joins succeed");
            var bodies = await Task.WhenAll(simultaneous.Select(response => response.Content.ReadFromJsonAsync<JsonElement>()));
            Check(bodies.Count(body => !body.GetProperty("alreadyRegistered").GetBoolean()) == 1, "one concurrent join creates membership");
            Check(await db.ExecuteScalarAsync<int>("SELECT count(*) FROM player_leagues WHERE league_id=74 AND player_id=@playerId", new { playerId }) == 1,
                "concurrent joins store one membership");
        }
        finally { foreach (var response in simultaneous) response.Dispose(); }
        await db.ExecuteAsync("UPDATE players SET user_link=1 WHERE id=@playerId", new { playerId });
        Check((await Join()).StatusCode == HttpStatusCode.Forbidden, "inconsistent verified identity");
        await db.ExecuteAsync("UPDATE players SET user_link=876630 WHERE id=@playerId", new { playerId });
        Console.WriteLine("PASS league registration session ownership, verification, CSRF, idempotence, reconciliation, closed/missing leagues, cancellation and concurrent joins");
    }
    static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL league registration: " + name); }
}
