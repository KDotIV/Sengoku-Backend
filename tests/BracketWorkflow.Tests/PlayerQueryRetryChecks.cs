using System.Net;
using System.Text;
using System.Text.Json;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Players;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Players;

static class PlayerQueryRetryChecks
{
    public static async Task Run()
    {
        await BracketValidation();
        await PrefixedLookup();
        await CompletedHistory();
        await BracketDownloads();
        await PlayerCards();
        await Failure("null data without errors", (_, _) => Reply("{\"data\":null}"), [1, 1, 1], "null player data");
        await Failure("GraphQL errors", (_, _) => Reply("{\"errors\":[{\"message\":\"upstream failed\"}]}"), [1, 1, 1], "upstream failed");
        await Failure("later page exhaustion", (page, _) => page == 1 ? Reply(Page(1, 3)) : Reply("{\"data\":null}"), [1, 2, 2, 2]);
        await Failure("missing pagination metadata", (_, _) => Reply("{\"data\":{\"event\":{\"entrants\":{\"nodes\":[]}}}}"), [1, 1, 1], "pagination metadata");

        using var handler = new Responses((page, call) => call == 1 ? Reply("{\"data\":null}") : Reply(Page(page, 2)));
        using var client = Client(handler);
        var result = await Service(client).QueryPlayerDataFromStartgg(1723525);
        Assert(handler.Pages.SequenceEqual([1, 1, 2]), "successful retry must advance normally");
        Assert(result!.TournamentLink.Entrants.Nodes.Select(x => x.Id).SequenceEqual([1, 2]), "successful pages must not duplicate entrants");
        Console.WriteLine("PASS player query recovery and successful pagination");

        using var emptyHandler = new Responses((_, _) => Reply(Page(1, 0)));
        using var emptyClient = Client(emptyHandler);
        var empty = await Service(emptyClient).QueryPlayerDataFromStartgg(1723525);
        Assert(empty!.TournamentLink.Entrants.Nodes.Count == 0 && emptyHandler.Pages.Count == 1, "empty event terminates");
        Console.WriteLine("PASS player query empty event terminates");
        await IntakeIntegrity();
        await RateLimits();
        Console.WriteLine("10 player query retry regression checks passed (mock HTTP; no start.gg requests).");
    }

    private static async Task PlayerCards()
    {
        var asOf=new DateTimeOffset(2026,12,5,12,0,0,TimeSpan.Zero);
        JObject Event(int id,int tournament,int game,int placement,int entrants,bool dq=false,bool final=true,int months=1,int player=10) => new() {
            ["id"]=id,["slug"]=$"tournament/t{tournament}/event/e{id}",["name"]="Event "+id,["type"]=1,
            ["startAt"]=asOf.AddMonths(-months).ToUnixTimeSeconds(),["numEntrants"]=entrants,
            ["videogame"]=new JObject {["id"]=game,["name"]="Game "+game},["tournament"]=new JObject {["id"]=tournament,["name"]="Tournament "+tournament},
            ["userEntrant"]=new JObject {["id"]=id+100,["isDisqualified"]=dq,["participants"]=new JArray(new JObject {["player"]=new JObject {["id"]=player}}),
                ["standing"]=new JObject {["placement"]=placement,["isFinal"]=final}}
        };
        var rows=new[] {Event(1,1,1,1,16),Event(2,1,2,1,32),Event(3,2,1,1,64),Event(4,3,2,2,100),
            Event(5,4,3,3,100),Event(6,5,1,4,8),Event(7,6,3,5,100),Event(8,7,9,1,1000,dq:true),
            Event(9,8,9,1,1000,months:-1),Event(10,9,9,1,1000,months:7),Event(11,10,2,1,1000,final:false),
            Event(12,11,9,1,1000,player:999),Event(13,12,4,6,10,months:6)};
        bool failSecond=false; int historyPages=0;
        using var handler=new QueryResponses(body => {
            string query=(string)body["query"]!;
            if (query.Contains("BracketPlayerProfile")) return Reply("{\"data\":{\"player\":{\"id\":10,\"gamerTag\":\"Current tag\",\"user\":{\"id\":123,\"images\":[{\"url\":\"https://images.start.gg/avatar.png\",\"width\":300.5}]}}}}");
            Assert(query.Contains("userEntrant(userId: $userId)") && !query.Contains("recentStandings"),"history must match stable user identity across gamerTag changes");
            Assert((int?)body["variables"]?["userId"]==123,"player and user IDs must not be confused");
            int page=(int)body["variables"]!["page"]!;historyPages++;
            if (failSecond && page==2) return Reply("{\"data\":null}");
            return Reply(new JObject {["data"]=new JObject {["user"]=new JObject {["events"]=new JObject {
                ["pageInfo"]=new JObject {["total"]=rows.Length,["totalPages"]=2,["page"]=page},
                ["nodes"]=new JArray(page==1 ? rows.Take(7) : rows.Skip(7))}}}}.ToString());
        });
        using var client=Client(handler);
        var service=Service(client);
        var card=await service.QueryBracketPlayerCard(10,asOf,default);
        Assert(historyPages==2 && card.WindowStart==asOf.AddMonths(-6),"complete history pagination and calendar-month window");
        Assert(card.ProfileImageUrl=="https://images.start.gg/avatar.png" && card.GamerTag=="Current tag","profile fields and floating image dimensions");
        Assert(card.TopGames.Select(x=>x.GameId).SequenceEqual([1,2,3]) && card.TopGames[0].EnteredEvents==3 && card.TopGames[1].EnteredEvents==3,
            "top games count unique eligible singles entries, excluding DQ, future, old and other players");
        Assert(card.BestPlacements.Select(x=>x.EventId).SequenceEqual([3,2,4,5,6]),"best five unique parent tournaments, larger field tie-break, and finalized standings only");
        failSecond=true;
        try { await service.QueryBracketPlayerCard(10,asOf,default); throw new Exception("Partial history was returned"); } catch (ApplicationException) { }
        using var privateHandler=new QueryResponses(_=>Reply("{\"data\":{\"player\":{\"id\":10,\"gamerTag\":\"Private\",\"user\":null}}}"));
        using var privateClient=Client(privateHandler);
        var hidden=await Service(privateClient).QueryBracketPlayerCard(10,asOf,default);
        Assert(hidden.HistoryStatus=="Unavailable" && hidden.ProfileImageUrl==null && hidden.BestPlacements.Count==0,"missing public user is explicit unavailable history");
        Console.WriteLine("PASS player cards: six-month window, complete pagination, stable identity, DQ exclusion, top games, unique best placements and private profiles");
    }

    private static async Task CompletedHistory()
    {
        const string slug="tournament/test/event/singles";
        var opponents=new[] {20,30,40,50,60,70,40,40};
        var rows=Enumerable.Range(0,8).Select(i => {
            var set=Fixture.Set((100+i).ToString(),i+1,Fixture.Slot("a",10,10),Fixture.Slot("b",opponents[i],opponents[i]));
            set.State=3; set.WinnerId=i==2 ? 40 : 10; set.CompletedAt=1000+i;
            set.FullRoundText=i==7 ? "Grand Final Reset" : "Round "+i;
            set.PhaseGroup=new() {Id=i<2 ? 1 : 2, BracketType="DOUBLE_ELIMINATION",DisplayIdentifier="A",
                Phase=new() {Id=i<2 ? 1 : 2,Name=i<2 ? "Pools" : "Top 8",PhaseOrder=i<2 ? 1 : 2}};
            if (i!=0 && i!=2) {set.Slots![0].PrereqId=(99+i).ToString();set.Slots[0].PrereqType="set";}
            if (i<4) {set.Slots![0].Standing=new() {Stats=new() {Score=new() {Value=i==2?0:2}}};
                set.Slots[1].Standing=new() {Stats=new() {Score=new() {Value=i==2?2:0}}};set.DisplayScore=i==2?"0 - 2":"2 - 0";}
            else set.DisplayScore=" - ";
            return set;
        }).ToList();
        var history=BracketCardBuilder.BuildPlayedHistory(rows.AsEnumerable().Reverse().ToList(),10,slug);
        Assert(history.Sets.Count==8 && history.Sets.Count(set=>set.Result=="Win")==7 && history.Sets.Count(set=>set.Result=="Loss")==1,"all completed matches survive across phases");
        Assert(history.Sets.Select(set=>set.OpponentStartggPlayerId).Distinct().Count()==6 && history.Sets.Count(set=>set.OpponentStartggPlayerId==40)==3,"repeated opponents remain separate sets");
        Assert(history.Sets.Last().RoundLabel=="Grand Final Reset" && history.Sets.Last().SetUrl.EndsWith("/set/107"),"reset identity and actual set link survive");
        Assert(history.Sets.Skip(4).All(set=>set.PlayerScore==null && set.OpponentScore==null && set.DisplayScore==null),"winner-only results never invent numeric scores");
        rows[7].CompletedAt=null;
        history=BracketCardBuilder.BuildPlayedHistory(rows,10,slug);
        Assert(history.Order=="PhaseProgressionFallback" && history.Sets.Last().CompletedAt==null,"missing timestamps remain missing with explicit ordering fallback");
        rows[7].Slots![0].Standing=new() {Stats=new() {Score=new() {Value=-1,DisplayValue="DQ"}}};rows[7].DisplayScore="DQ - 0";
        Assert(BracketCardBuilder.BuildPlayedHistory(rows,10,slug).Sets.Last().DisplayScore=="DQ - 0" &&
            BracketCardBuilder.BuildPlayedHistory(rows,10,slug).Sets.Last().PlayerScore==null,"published DQ text survives without a negative fabricated game score");
        rows[7].WinnerId=null;
        Assert(BracketCardBuilder.BuildPlayedHistory(rows,10,slug).Sets.Last().Result=="Unresolved","completed but unresolved outcome is not guessed");
        var bye=Fixture.Set("200",1,Fixture.Slot("a",10,10),new SengokuProvider.Library.Models.Events.Slot {Seed=new() {IsBye=true}});
        bye.State=3;bye.WinnerId=10;bye.PhaseGroup=rows[0].PhaseGroup;
        var byeHistory=BracketCardBuilder.BuildPlayedHistory([bye],10,slug);
        Assert(byeHistory.Sets.Count==0 && byeHistory.Byes==1,"byes are counted separately from actual opponents");
        bye.Slots![1].Seed=null;bye.Slots[1].PrereqType="bye";
        Assert(BracketCardBuilder.BuildPlayedHistory([bye],10,slug).Byes==1,"published bye prerequisite is authoritative without a seed");
        bye.WinnerId=null;
        try {BracketCardBuilder.BuildPlayedHistory([bye],10,slug);throw new Exception("Unresolved bye accepted");}
        catch (SengokuProvider.Library.Models.Events.IncompleteBracketException) { }
        bye.WinnerId=10;bye.Slots[1].PrereqType=null;
        try {BracketCardBuilder.BuildPlayedHistory([bye],10,slug);throw new Exception("Missing opponent guessed as a bye");}
        catch (SengokuProvider.Library.Models.Events.IncompleteBracketException) { }
        Assert(BracketCardBuilder.BuildPlayedHistory([],10,slug).Sets.Count==0,"verified empty entrant history is valid");
        var old=Newtonsoft.Json.JsonConvert.DeserializeObject<BracketSnapshot>("{\"State\":\"Completed\"}")!;
        Assert(old.PlayedSets==null && old.PlayedSetsStatus=="NotCaptured" && old.FinalPlacement==null,"old snapshots never masquerade as verified empty history");
        try {BracketCardBuilder.BuildPlayedHistory([rows[0],rows[0]],10,slug);throw new Exception("Duplicate history accepted");}
        catch (SengokuProvider.Library.Models.Events.IncompleteBracketException) { }
        rows[0].PhaseGroup!.BracketType="SWISS";
        try {BracketCardBuilder.BuildPlayedHistory([rows[0]],10,slug);throw new Exception("Unsupported completed history accepted");}
        catch (ArgumentException) { }

        var pages=new List<int>(); bool failSecond=false;
        using var handler=new QueryResponses(body => {
            Assert(body["query"]!.Value<string>()!.Contains("filters: {state: [3], showByes: true}"),"history explicitly includes completed byes and excludes unplayed previews");
            int page=(int)body["variables"]!["page"]!;pages.Add(page);
            if (failSecond && page==2) return Reply("{\"data\":null}");
            return Reply(new JObject {["data"]=new JObject {["entrant"]=new JObject {
                ["id"]=10,["event"]=new JObject {["id"]=1},["paginatedSets"]=new JObject {
                    ["pageInfo"]=new JObject {["total"]=2,["totalPages"]=2,["page"]=page},
                    ["nodes"]=new JArray(new JObject {["id"]=page,["event"]=new JObject {["id"]=1}})}}}}.ToString());
        });
        using var client=Client(handler);
        Assert((await Service(client).QueryBracketPlayedSets(10,1,default)).Count==2 && pages.SequenceEqual([1,2]),"entrant history downloads all pages");
        pages.Clear();failSecond=true;
        try {await Service(client).QueryBracketPlayedSets(10,1,default);throw new Exception("Partial history accepted");}
        catch (ApplicationException) { }
        Assert(pages.SequenceEqual([1,2,2,2]),"failed later history page aborts after bounded retries");
        Console.WriteLine("PASS completed history across pools, repeated opponents, reset, scores, DQs, byes, missing times/results, legacy captures and incomplete pagination");
    }

    private static async Task PrefixedLookup()
    {
        const string slug="tournament/test/event/singles";
        using var handler=new QueryResponses(body => {
            string query=(string)body["query"]!;
            if (query.Contains("BracketEventDiscovery"))
                return Reply("{\"data\":{\"event\":{\"id\":1,\"slug\":\"tournament/test/event/singles\",\"name\":\"Singles\",\"type\":1}}}");
            return Reply("""
                {"data":{"event":{"id":1,"type":1,"entrants":{"pageInfo":{"total":2,"totalPages":1,"page":1},"nodes":[
                  {"id":10,"participants":[{"player":{"id":100,"gamerTag":"Lucky","prefix":"ONi"}}]},
                  {"id":20,"participants":[{"player":{"id":200,"gamerTag":"Lucky","prefix":"Other"}}]}
                ]}}}}
                """);
        });
        using var client=Client(handler);var service=Service(client);
        var discovery=await service.LookupBracketPlayers(new() {TournamentSlug="https://www.start.gg/"+slug},default);
        Assert(discovery.Events.Single().EventSlug==slug && discovery.Players.Count==0,"full event URL supports discovery without a player filter");
        foreach (var name in new[] {"ONi Lucky","oni | lucky"," ONi Lucky "})
        {
            var lookup=await service.LookupBracketPlayers(new() {TournamentSlug=slug,PlayerName=name},default);
            Assert(lookup.Players.Single().StartggPlayerId==100 && lookup.Players[0].Prefix=="ONi","documented prefix forms match the separate sponsor field");
        }
        Assert((await service.LookupBracketPlayers(new() {TournamentSlug=slug,PlayerName="lucky"},default)).Players.Count==2,"duplicate gamerTags remain ambiguous");
        Assert((await service.LookupBracketPlayers(new() {TournamentSlug=slug,PlayerName="Unknown Lucky"},default)).Players.Count==0,"unknown prefixes are never stripped heuristically");
        Assert((await service.LookupBracketPlayers(new() {TournamentSlug=slug,StartggPlayerId=200},default)).Players.Single().EntrantId==20,"stable external ID selects the intended entrant");
        Console.WriteLine("PASS sponsor-prefixed/exact/ambiguous/empty player matching and event URL discovery");
    }

    private static async Task BracketValidation()
    {
        const string eventSlug = "tournament/test/event/singles";
        async Task Reject(string name, string json, Func<PlayerQueryService, Task> query, string message)
        {
            var calls = 0;
            using var handler = new QueryResponses(_ => { calls++; return Reply(json); });
            using var client = Client(handler);
            try { await query(Service(client)); throw new Exception("Validation was not rejected: " + name); }
            catch (ArgumentException ex) { Assert(ex.Message == message, name + ": original validation message preserved"); }
            Assert(calls == 1, name + ": successful validation response must not be retried");
        }
        Task Lookup(PlayerQueryService service) => service.LookupBracketPlayers(new BracketLookupRequest { TournamentSlug = eventSlug, PlayerName = "test" }, default);
        await Reject("missing tournament", "{\"data\":{\"tournament\":null}}",
            service => service.LookupBracketPlayers(new() { TournamentSlug = "tournament/missing" }, default),
            "Tournament not found or its events are not public.");
        await Reject("non-singles lookup", "{\"data\":{\"event\":{\"id\":1,\"type\":1,\"teamRosterSize\":{\"maxPlayers\":2}}}}", Lookup,
            "A public singles event is required.");
        await Reject("missing event", "{\"data\":{\"event\":null}}", Lookup, "A public singles event is required.");
        await Reject("missing player", "{\"data\":{\"player\":null,\"event\":{\"id\":1,\"type\":1}}}",
            service => service.QueryBracketEvent(eventSlug, 10, default), "The player and a public singles event are required.");
        await Reject("non-singles snapshot", "{\"data\":{\"player\":{\"id\":10},\"event\":{\"id\":1,\"type\":1,\"teamRosterSize\":{\"maxPlayers\":2}}}}",
            service => service.QueryBracketEvent(eventSlug, 10, default), "The player and a public singles event are required.");

        var transportCalls = 0;
        using (var handler = new QueryResponses(_ => ++transportCalls == 1
            ? Reply("{}", HttpStatusCode.ServiceUnavailable) : Reply("{\"data\":{\"tournament\":{\"events\":[]}}}")))
        using (var client = Client(handler))
            Assert((await Service(client).LookupBracketPlayers(new() { TournamentSlug = "tournament/test" }, default)).Events.Count == 0
                && transportCalls == 2, "transient 503 retries and recovers");
        var rejectedCalls = 0;
        using (var handler = new QueryResponses(_ => { rejectedCalls++; return Reply("{}", HttpStatusCode.Forbidden); }))
        using (var client = Client(handler))
        {
            try { await Service(client).LookupBracketPlayers(new() { TournamentSlug = "tournament/test" }, default); throw new Exception("Expected upstream 403"); }
            catch (GraphQLHttpRequestException ex) { Assert(ex.StatusCode == HttpStatusCode.Forbidden && rejectedCalls == 1, "upstream authorization errors are not retried or reclassified"); }
        }
        foreach (var error in new Exception[] { new OperationCanceledException("cancelled"), new InvalidOperationException("programming error") })
        {
            var calls = 0;
            using var handler = new QueryResponses(_ => { calls++; throw error; });
            using var client = Client(handler);
            try { await Service(client).LookupBracketPlayers(new() { TournamentSlug = "tournament/test" }, default); throw new Exception("Expected original failure"); }
            catch (Exception ex) when (ReferenceEquals(ex, error) || error is OperationCanceledException && ex is OperationCanceledException)
            { Assert(calls == 1, "cancellation/programming errors never retry"); }
        }
        Console.WriteLine("PASS bracket validation exceptions/messages and one-attempt failures; transient recovery, cancellation and upstream authorization classification");
    }

    private sealed class QueryResponses(Func<JObject,HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            respond(JObject.Parse(await request.Content!.ReadAsStringAsync(ct)));
    }

    private static async Task BracketDownloads()
    {
        static string BracketPage(int page) => new JObject { ["data"] = new JObject { ["phaseGroup"] = new JObject {
            ["id"]=7, ["bracketType"]="SINGLE_ELIMINATION", ["displayIdentifier"]="A",
            ["sets"]=new JObject { ["pageInfo"]=new JObject { ["total"]=2, ["totalPages"]=2, ["page"]=page },
                ["nodes"]=new JArray(new JObject { ["id"]="set-"+page, ["slots"]=new JArray() }) } } } }.ToString();
        async Task Reject(string name, Func<int,int,HttpResponseMessage> replies, int[] pages)
        {
            using var handler = new Responses(replies); using var client = Client(handler);
            try { await Service(client).QueryBracketDataFromStartggByBracketId(7); throw new Exception("Partial bracket returned: " + name); }
            catch (ApplicationException) { }
            Assert(handler.Pages.SequenceEqual(pages), name + ": bounded retry on failed page");
            Console.WriteLine("PASS bracket download rejects " + name);
        }
        await Reject("null later page", (page,_) => Reply(page==1 ? BracketPage(page) : "{\"data\":{\"phaseGroup\":null}}"), [1,2,2,2]);
        await Reject("null sets", (_,_) => Reply("{\"data\":{\"phaseGroup\":{\"id\":7,\"bracketType\":\"SINGLE_ELIMINATION\",\"sets\":null}}}"), [1,1,1]);
        await Reject("null pagination", (_,_) => Reply("{\"data\":{\"phaseGroup\":{\"id\":7,\"bracketType\":\"SINGLE_ELIMINATION\",\"sets\":{\"nodes\":[],\"pageInfo\":null}}}}"), [1,1,1]);
        await Reject("GraphQL errors with partial data", (page,_) => Reply(page==1 ? BracketPage(page) : "{\"errors\":[{\"message\":\"partial\"}],\"data\":{\"phaseGroup\":{\"id\":7}}}"), [1,2,2,2]);
        await Reject("missing pagination", (_,_) => Reply("{\"data\":{\"phaseGroup\":{\"id\":7,\"bracketType\":\"SINGLE_ELIMINATION\",\"sets\":{\"nodes\":[]}}}}"), [1,1,1]);
        await Reject("duplicate page leaves missing sets", (page,_) => { var body=JObject.Parse(BracketPage(page)); body["data"]!["phaseGroup"]!["sets"]!["nodes"]![0]!["id"]="set-1"; return Reply(body.ToString()); }, [1,2]);
        string[] original; lock (BearerConstants.TokenQueue) original=BearerConstants.TokenQueue.ToArray();
        try
        {
            Tokens();
            await Reject("exhausted later-page rate limit", (page,_) => page==1 ? Reply(BracketPage(page)) : Reply("{}",HttpStatusCode.TooManyRequests), [1,2,2,2]);
        }
        finally { Tokens(original); }
        using var recovered = new Responses((page,call) => Reply(call==2 ? "{\"data\":null}" : BracketPage(page)));
        using var recoveredClient = Client(recovered);
        var result = await Service(recoveredClient).QueryBracketDataFromStartggByBracketId(7);
        Assert(recovered.Pages.SequenceEqual([1,2,2]) && result.PhaseGroup!.Sets.Nodes!.Count==2, "recovered download retains every set exactly once");
        Console.WriteLine("PASS bracket download resumes the failed page and returns a complete snapshot");
    }

    private static async Task IntakeIntegrity()
    {
        using var rejected = new Responses((_, _) => Reply("{}", HttpStatusCode.Forbidden));
        using var rejectedClient = Client(rejected);
        try
        {
            await Service(rejectedClient).QueryPlayerDataFromStartgg(1723525);
            throw new Exception("Forbidden intake was treated as a valid capture");
        }
        catch (GraphQLHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden) { }
        Assert(rejected.Pages.Count == 1, "A permanent authorization error must not retry");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await Service(rejectedClient).QueryPlayerDataFromStartgg(1723525, cancelled.Token);
            throw new Exception("Cancelled intake started");
        }
        catch (OperationCanceledException) { }
        Assert(rejected.Pages.Count == 1, "Cancellation must reach the permit wait before a request");

        using var repeated = new Responses((page, _) => Reply(Page(1, 2)));
        using var repeatedClient = Client(repeated);
        try
        {
            await Service(repeatedClient).QueryPlayerDataFromStartgg(1723525);
            throw new Exception("Repeated page returned a partial capture");
        }
        catch (ApplicationException ex) when (ex.InnerException is IncompleteIntakeException) { }
        Assert(repeated.Pages.SequenceEqual([1,2,2,2]), "A repeated page must not advance the player capture");

        using var history = new Responses((page, _) => Reply(JsonHistory(page)));
        using var historyClient = Client(history);
        var result = await Service(historyClient).QueryStartggPreviousEventData(42, "Sample", 0);
        Assert(result.PlayerQuery.User!.Events.Nodes.Select(item => item.Id).SequenceEqual([11, 12]) &&
            history.Pages.SequenceEqual([1,2]), "Historical intake must load both pages exactly once");
        Assert(history.Queries.All(query => query.Contains("events(query: {page: $pageNum", StringComparison.Ordinal)),
            "History must pass the page variable to Start.gg");
        Console.WriteLine("PASS player history pagination, repeated page, cancellation and terminal authorization");

        static string JsonHistory(int page) => JsonSerializer.Serialize(new
        {
            data = new { player = new { id = 42, user = new { id = 43, events = new {
                nodes = new[] { new { id = 10 + page, entrants = new { nodes = Array.Empty<object>(),
                    pageInfo = new { page = 1, perPage = 10, total = 0, totalPages = 0 } } } },
                pageInfo = new { page, perPage = 1, total = 2, totalPages = 2 }
            } } } }
        });
    }

    private static async Task RateLimits()
    {
        string[] original;
        lock (BearerConstants.TokenQueue) original = BearerConstants.TokenQueue.ToArray();
        try
        {
            Tokens("test-token", "next-token");
            using (var handler = new Responses((page, call) => call is >= 2 and <= 4
                ? Reply("{}", HttpStatusCode.TooManyRequests) : Reply(Page(page, 3))))
            using (var client = Client(handler))
            {
                var service = Service(client);
                client.HttpClient.DefaultRequestHeaders.Add("X-Test", "preserve-me");
                var result = await service.QueryPlayerDataFromStartgg(1723525);
                Assert(handler.Pages.SequenceEqual([1, 2, 2, 2, 2, 3]), "rotation must retry the same page");
                Assert(handler.Bearers.SequenceEqual(["test-token", "test-token", "test-token", "test-token", "next-token", "next-token"]), "rotation must skip current token");
                Assert(result!.TournamentLink.Entrants.Nodes.Select(x => x.Id).SequenceEqual([1, 2, 3]), "rotation must retain completed pages without duplicates");
                Assert(client.HttpClient.DefaultRequestHeaders.Contains("X-Test"), "rotation must preserve other headers");
            }
            Console.WriteLine("PASS rate limit rotation resumes same page and retains data");

            Tokens("test-token", "next-token", "test-token", "third-token");
            using (var handler = new Responses((_, _) => Reply("{}", HttpStatusCode.TooManyRequests)))
            using (var client = Client(handler))
            {
                try { await Service(client).QueryPlayerDataFromStartgg(1723525); throw new Exception("Expected token exhaustion"); }
                catch (ApplicationException ex) { Assert(ex.Message.Contains("exhausting the token rotation"), "token exhaustion error"); }
                Assert(handler.Pages.SequenceEqual([1, 1, 1, 1, 1, 1, 1, 1, 1]), "all exhausted tokens must stop without looping");
                Assert(handler.Bearers.Distinct().Count() == 3, "all distinct bearers must be tried despite duplicates in the queue");
            }
            Console.WriteLine("PASS exhausted bearer pool terminates");

            Tokens();
            using (var handler = new Responses((_, _) => Reply("{}", HttpStatusCode.TooManyRequests)))
            using (var client = Client(handler))
            {
                try { await Service(client).QueryPlayerDataFromStartgg(1723525); throw new Exception("Expected token exhaustion"); }
                catch (ApplicationException ex) { Assert(ex.Message.Contains("exhausting the token rotation"), "empty token pool error"); }
                Assert(handler.Pages.Count == 3, "empty token pool cannot reset retries indefinitely");
            }
            Console.WriteLine("PASS empty bearer pool terminates safely");

            Tokens("test-token", "next-token");
            using (var handler = new Responses((_, _) => Reply("{}")))
            using (var client = Client(handler))
            {
                var throttler = new RequestThrottler(null!);
                var pause = throttler.PauseRequests(client);
                var waiting = throttler.WaitIfPaused();
                Assert(!waiting.IsCompleted, "waiters must block during cooldown");
                await pause;
                await waiting.WaitAsync(TimeSpan.FromSeconds(1));
            }
            Console.WriteLine("PASS throttler blocks waiters until cooldown finishes");
        }
        finally { Tokens(original); }
    }

    private static void Tokens(params string[] tokens)
    {
        lock (BearerConstants.TokenQueue)
        {
            BearerConstants.TokenQueue.Clear();
            foreach (var token in tokens) BearerConstants.TokenQueue.Enqueue(token);
        }
    }

    private static async Task Failure(string name, Func<int, int, HttpResponseMessage> response, int[] pages, string? cause = null)
    {
        using var handler = new Responses(response);
        using var client = Client(handler);
        try
        {
            await Service(client).QueryPlayerDataFromStartgg(1723525);
            throw new Exception($"{name}: returned incomplete data instead of aborting");
        }
        catch (ApplicationException ex)
        {
            Assert(ex.Message.Contains("after 3 attempts"), name + ": exhaustion message");
            Assert(cause == null || ex.InnerException?.Message.Contains(cause) == true, name + ": original error preserved");
        }
        Assert(handler.Pages.SequenceEqual(pages), name + ": must stop after three attempts on the failed page");
        Console.WriteLine($"PASS player query {name}");
    }

    private static PlayerQueryService Service(GraphQLHttpClient client)
    {
        var values = new Dictionary<string, string?> { ["GraphQLSettings:PlayerBearer"] = "test-token" };
        lock (BearerConstants.TokenQueue)
        {
            int index = 0;
            foreach (var token in BearerConstants.TokenQueue)
                values[$"GraphQLSettings:Bearer:{index++}"] = token;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new PlayerQueryService("", config, client, new RequestThrottler(config), null!);
    }
    private static GraphQLHttpClient Client(HttpMessageHandler handler) => new(
        new GraphQLHttpClientOptions { EndPoint = new Uri("https://unit-test.invalid/graphql"), EnableAutomaticPersistedQueries = _ => false },
        new NewtonsoftJsonSerializer(), new HttpClient(handler));
    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static string Page(int page, int totalPages) =>
        new JObject { ["data"] = new JObject { ["event"] = new JObject { ["id"] = 1723525,
            ["tournament"] = new JObject { ["id"] = 17 },
            ["entrants"] = new JObject { ["nodes"] = totalPages == 0 ? new JArray() : new JArray(new JObject { ["id"] = page }),
                ["pageInfo"] = new JObject { ["totalPages"] = totalPages, ["page"] = page, ["perPage"] = 1, ["total"] = totalPages } } } } }.ToString();
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Responses(Func<int, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<int> Pages { get; } = [];
        public List<string> Queries { get; } = [];
        public List<string?> Bearers { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var page = (body["variables"]!["pageNum"] ?? body["variables"]!["page"])!.Value<int>();
            Pages.Add(page);
            Queries.Add(body["query"]!.Value<string>()!);
            Bearers.Add(request.Headers.Authorization?.Parameter);
            if (Pages.Count > 12) throw new OperationCanceledException("Test guard: query failed to terminate.");
            return respond(page, Pages.Count);
        }
    }
}
