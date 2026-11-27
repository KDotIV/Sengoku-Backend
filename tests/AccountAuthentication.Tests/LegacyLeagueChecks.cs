using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SengokuDispatcher.Library.Services.Comms;
using SengokuDispatcher.Library.Workflows.Legends;
using SengokuProvider.Library.Services.Legends;
using System.Net;
using System.Net.Http.Json;

// Real middleware/session/CSRF requests; spies ensure denied requests never reach a workflow.
sealed class LegacyLeagueChecks
{
    readonly List<(string Method, object?[] Args)> calls = [];
    bool failQuery;
    public void Configure(IServiceCollection services)
    {
        services.AddSingleton(Stub<ILegendIntakeService>());
        services.AddSingleton(Stub<ILegendQueryService>());
        services.AddSingleton(Stub<ILegendsOperations>());
        services.AddSingleton(Stub<IDiscordWebhookHandler>());
    }
    T Stub<T>() where T : class => Proxy.For<T>((method, args) => {
        calls.Add((method, args ?? []));
        if (method == nameof(ILegendsOperations.AddUserToLeague)) throw new Exception("Retired workflow invoked");
        if (failQuery) throw new Exception("private-database-message");
        var resultType = typeof(T).GetMethods().First(m => m.Name == method).ReturnType.GenericTypeArguments.Single();
        var value = resultType == typeof(string) ? "ok" : Activator.CreateInstance(resultType);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType).Invoke(null, [value]);
    });
    sealed record Call(HttpMethod Method, string Path, object? Body = null);
    public async Task Run(HttpClient client, NpgsqlConnection db, int userId, string csrf)
    {
        var adminWrites = new[] {
            new Call(HttpMethod.Post, "SendLeaderboardUpdateMessage", new { webhookUrl="https://discord.com/api/webhooks/123456789012345678/local-test", messageContent="Test", roleMentionIds=new[]{"1"} }),
            new Call(HttpMethod.Post, "AddTournamentToLeague", new { tournamentIds=new[]{1}, leagueId=71 }),
            new Call(HttpMethod.Put, "UpdateLeaderboardStandingsLeague", new { leagueIds=new[]{71} }),
            new Call(HttpMethod.Post, "AddPlayerToLeague", new { playerIds=new[]{1}, leagueId=71 }),
            new Call(HttpMethod.Post, "OnboardTournamentStandingstoLeague", new { tournamentLinks=new[]{1}, eventLinkSlug="tournament/local", leagueId=71, gameIds=new[]{33945}, open=true }),
            new Call(HttpMethod.Post, "CreateLeagueByOrg", new { leagueName="Local", orgId=1, startDate="2026-11-27T00:00:00Z", endDate="2026-12-27T00:00:00Z", gameId=33945 })
        };
        object Create(int id, int org=0) => new { userId=id, userName="Spoofed", orgId=org, orgName="Local", tournamentIds=new[]{1} };
        var personalWrites = new[] {
            new Call(HttpMethod.Post, "CreateNewRunnerBoard", Create(userId)),
            new Call(HttpMethod.Put, "AddTournamentToRunnerBoard", Create(userId)),
            new Call(HttpMethod.Post, $"AddLeagueToUser?leagueId=71&userId={userId}")
        };
        var retired = new Call(HttpMethod.Post, "RegisterUserToLeague", new { playerId=999999 });
        using var anonymous = new HttpClient { BaseAddress=client.BaseAddress };
        async Task<HttpResponseMessage> Send(Call call, bool token=true, HttpClient? actor=null)
        {
            var request = new HttpRequestMessage(call.Method, "/api/leagues/"+call.Path);
            if (call.Body != null) request.Content=JsonContent.Create(call.Body);
            if (token) request.Headers.Add("X-CSRF-TOKEN", csrf);
            return await (actor ?? client).SendAsync(request);
        }
        async Task Denied(Call call, HttpStatusCode status, bool token=true, HttpClient? actor=null)
        {
            calls.Clear(); using var response = await Send(call, token, actor);
            Check(response.StatusCode==status, call.Path+" expected "+status+", got "+response.StatusCode);
            Check(calls.Count==0, "denial reached workflow: "+call.Path);
        }
        foreach (var call in adminWrites.Concat(personalWrites).Append(retired).Append(new(HttpMethod.Get,"GetCurrentRunnerBoard")))
            await Denied(call, HttpStatusCode.Unauthorized, actor:anonymous);
        foreach (var path in new[]{ "GetAvailableLeagues", "GetLeaguesByLeagueIds?leagueIds=71", "GetLeaguesByOrgId?orgId=1", "GetLeagueTournamentSchedule?leagueIds=71", "GetLeaderboardResultsByLeagueId?leagueIds=71&topN=3" })
        {
            using var response = await Send(new(HttpMethod.Get,path), false, anonymous);
            Check(response.IsSuccessStatusCode, "public browsing: "+path);
        }
        foreach (var call in adminWrites) await Denied(call, HttpStatusCode.Forbidden);
        foreach (var call in personalWrites.Append(retired)) await Denied(call, HttpStatusCode.BadRequest, false);
        await Denied(retired, HttpStatusCode.Gone);
        foreach (var call in new[] {
            new Call(HttpMethod.Get,$"GetCurrentRunnerBoard?userId={userId+1}"),
            new Call(HttpMethod.Post,$"AddLeagueToUser?leagueId=71&userId={userId+1}"),
            new Call(HttpMethod.Post,"CreateNewRunnerBoard",Create(userId+1)),
            new Call(HttpMethod.Put,"AddTournamentToRunnerBoard",Create(userId+1)),
            new Call(HttpMethod.Post,"CreateNewRunnerBoard",Create(userId,9)),
            new Call(HttpMethod.Put,"AddTournamentToRunnerBoard",Create(userId,9))
        }) await Denied(call,HttpStatusCode.Forbidden);
        await Denied(new(HttpMethod.Post,"AddLeagueToUser?leagueId=0"),HttpStatusCode.BadRequest);
        foreach (var call in personalWrites.Append(new(HttpMethod.Get,"GetCurrentRunnerBoard")))
        {
            calls.Clear(); using var response = await Send(call);
            Check(response.IsSuccessStatusCode && calls.Count==1,"owned action: "+call.Path);
            if (call.Path=="CreateNewRunnerBoard") Check((int)calls[0].Args[1]! == userId && (string)calls[0].Args[2]! != "Spoofed", "session identity/name used");
        }
        // Elevate this disposable account and prove the same session observes role changes.
        await db.ExecuteAsync("INSERT INTO user_permissions(id,user_type) VALUES(@userId,0)",new { userId });
        try
        {
            foreach (var call in adminWrites) await Denied(call,HttpStatusCode.BadRequest,false);
            foreach (var call in adminWrites)
            {
                calls.Clear(); using var response = await Send(call);
                Check(response.IsSuccessStatusCode && calls.Count==1,"authorized admin: "+call.Path);
            }
            await Denied(new(HttpMethod.Post,"AddTournamentToLeague",new { tournamentIds=Array.Empty<int>(),leagueId=71 }),HttpStatusCode.BadRequest);
            foreach (var method in new[]{ HttpMethod.Post,HttpMethod.Put })
            {
                var path=method==HttpMethod.Post ? "CreateNewRunnerBoard" : "AddTournamentToRunnerBoard";
                await Denied(new(method,path,Create(userId+1,9)),HttpStatusCode.Forbidden);
                calls.Clear(); using var response=await Send(new(method,path,Create(userId,9)));
                Check(response.IsSuccessStatusCode && calls.Count==1,"admin organization board");
            }
            await Denied(retired,HttpStatusCode.Gone);
        }
        finally { await db.ExecuteAsync("DELETE FROM user_permissions WHERE id=@userId",new { userId }); }
        await Denied(adminWrites[0],HttpStatusCode.Forbidden);
        failQuery=true;
        using var failed=await Send(new(HttpMethod.Get,"GetAvailableLeagues"),false,anonymous);
        Check(failed.StatusCode==HttpStatusCode.InternalServerError && !(await failed.Content.ReadAsStringAsync()).Contains("private-database-message"),"safe failure response");
        failQuery=false;
        Console.WriteLine("PASS legacy league public reads, session ownership, administrator writes, CSRF, role revocation, retirement and no denied side effects");
    }
    static void Check(bool ok,string name) { if(!ok) throw new Exception("FAIL legacy league authorization: "+name); }
}
