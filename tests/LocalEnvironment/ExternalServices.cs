using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace LocalEnvironment;

public sealed class ExternalServices
{
    public const string Webhook = "https://discord.com/api/webhooks/123456789012345678/local-only-webhook-token-1234567890";
    public ConcurrentQueue<JsonElement> Digests { get; } = new();
    public int Acknowledgements;
    public int GraphQlCalls;
    public int BracketPhase;
    public int BracketHistoryQueries;
    public ConcurrentDictionary<string, int> BracketValidationQueries { get; } = new();
    public ConcurrentQueue<int> PlayerIntakes { get; } = new();
    public DateTimeOffset BracketStart { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(3).AddHours(1).ToUnixTimeSeconds());
    public HttpMessageHandler Handler() => new Transport(this);

    private sealed class Transport(ExternalServices state) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object payload;
            if (request.RequestUri?.Host == "discord.com")
            {
                if (request.Method == HttpMethod.Get)
                    payload = new { id = "123456789012345678", type = 1, guild_id = "123456789012345679", channel_id = "123456789012345680" };
                else
                {
                    if (request.Content?.Headers.ContentType?.MediaType == "application/json")
                    {
                        using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                        state.Digests.Enqueue(body.RootElement.Clone());
                    }
                    else Interlocked.Increment(ref state.Acknowledgements);
                    payload = new { id = "123456789012345681" };
                }
            }
            else if (request.RequestUri?.Host == "api.start.gg")
            {
                payload = request.RequestUri.AbsolutePath == "/oauth/access_token"
                    ? new { access_token = "local-only-token" } as object
                    : new { data = new { currentUser = new { id = 900501, name = "Local Newcomer", slug = "user/local-newcomer", player = new { id = 900502, gamerTag = "Local Newcomer" } } } };
            }
            else if (request.RequestUri?.Host == "startgg.local.test")
            {
                Interlocked.Increment(ref state.GraphQlCalls);
                var now = DateTimeOffset.UtcNow;
                var query = await request.Content!.ReadAsStringAsync(ct);
                using var queryRequest = JsonDocument.Parse(query);
                var querySlug = queryRequest.RootElement.TryGetProperty("variables", out var queryVariables) &&
                    queryVariables.ValueKind == JsonValueKind.Object && queryVariables.TryGetProperty("slug", out var slugValue)
                    ? slugValue.GetString() : null;
                if (querySlug?.StartsWith("tournament/invalid-", StringComparison.Ordinal) == true)
                {
                    state.BracketValidationQueries.AddOrUpdate(querySlug, 1, (_, count) => count + 1);
                    payload = querySlug.Contains("invalid-download", StringComparison.Ordinal)
                        ? new { data = (object?)null }
                        : query.Contains("BracketEvents", StringComparison.Ordinal)
                            ? new { data = new { tournament = (object?)null } }
                            : new { data = new { player = new { id = 900502 }, @event = new { id = 900002, type = 1, teamRosterSize = new { maxPlayers = 2 } } } };
                }
                else if (query.Contains("BracketEvents", StringComparison.Ordinal))
                    payload=new {data=new {tournament=new {id=900001,events=new[] {
                        new {id=900002,slug="tournament/local-anime/event/strive",name="Strive",type=1,teamRosterSize=(object?)null,videogame=new {name="Strive"}},
                        new {id=900003,slug="tournament/local-anime/event/granblue",name="Granblue",type=1,teamRosterSize=(object?)null,videogame=new {name="Granblue"}}}}}};
                else if (query.Contains("BracketEventDiscovery",StringComparison.Ordinal))
                    payload=new {data=new {@event=new {id=900002,slug="tournament/local-anime/event/strive",name="Strive",type=1,teamRosterSize=(object?)null,videogame=new {name="Strive"}}}};
                else if (query.Contains("BracketPlayedSets",StringComparison.Ordinal))
                {
                    object[] sets = state.BracketPhase > 0 ? [new {
                        id=900100, identifier="A", state=3, round=1, fullRoundText="Final", winnerId=100,
                        completedAt=now.AddMinutes(-10).ToUnixTimeSeconds(), @event=new {id=900002},
                        phaseGroup=new {id=900010,displayIdentifier="Pool 1",bracketType="SINGLE_ELIMINATION",phase=new {id=1,name="Round 1",phaseOrder=1}},
                        slots=new[] {
                            new {id="a",entrant=new {id=100,name="Mirror",participants=new[] {new {player=new {id=900502,gamerTag="Mirror"}}}}},
                            new {id="b",entrant=new {id=200,name="Mirror",participants=new[] {new {player=new {id=900503,gamerTag="Mirror"}}}}}}
                    }] : [];
                    payload=new {data=new {entrant=new {id=100,@event=new {id=900002},paginatedSets=new {
                        pageInfo=new {total=sets.Length,totalPages=sets.Length==0?0:1,page=1},nodes=sets}}}};
                }
                else if (query.Contains("BracketEntrants",StringComparison.Ordinal))
                    payload=new {data=new {@event=new {id=900002,type=1,teamRosterSize=(object?)null,entrants=new {
                        pageInfo=new {total=2,totalPages=1,page=1},nodes=new[] {
                            new {id=100,participants=new[] {new {player=new {id=900502,gamerTag="Mirror"}}}},
                            new {id=200,participants=new[] {new {player=new {id=900503,gamerTag="Mirror"}}}}}}}}};
                else if (query.Contains("BracketIdentity",StringComparison.Ordinal))
                    payload=new {data=new {player=new {id=900502,user=new {id=900501}},@event=new {
                        id=900002,slug="tournament/local-anime/event/strive",name="Local Strive",state="ACTIVE",type=1,
                        startAt=now.AddHours(-1).ToUnixTimeSeconds(),teamRosterSize=(object?)null}}};
                else if (query.Contains("BracketAssignment",StringComparison.Ordinal))
                {
                    object Seed(int id,int order) => new {id,phase=new {id=order,name="Round "+order,phaseOrder=order,state="ACTIVE"},
                        phaseGroup=new {id,displayIdentifier="Pool "+order,bracketType="SINGLE_ELIMINATION",state=2,
                            startAt=now.AddHours(-1).ToUnixTimeSeconds(),firstRoundTime=(long?)null,wave=(object?)null,
                            phase=new {id=order,name="Round "+order,phaseOrder=order,state="ACTIVE"},progressionsOut=Array.Empty<object>()}};
                    payload=new {data=new {@event=new {userEntrant=new {id=100,name="Mirror",isDisqualified=false,
                        standing=new {placement=(int?)null,isFinal=false},participants=new[] {new {player=new {id=900502,gamerTag="Mirror"}}},
                        seeds=state.BracketPhase==2 ? new[] {Seed(900010,1),Seed(900011,2)} : new[] {Seed(900010,1)}}}}};
                }
                else if (query.Contains("PhaseGroupSets",StringComparison.Ordinal))
                {
                    using var body=JsonDocument.Parse(query);
                    int group=body.RootElement.GetProperty("variables").GetProperty("phaseGroupId").GetInt32();
                    bool done=group==900010 && state.BracketPhase>0;
                    payload=new {data=new {phaseGroup=new {id=group,displayIdentifier="Pool",bracketType="SINGLE_ELIMINATION",
                        sets=new {pageInfo=new {total=1,totalPages=1,page=1,perPage=50},nodes=new[] {
                            new {id="live-set",identifier="A",round=1,fullRoundText="Final",state=done?3:1,winnerId=done?(int?)100:null,
                                slots=new[] {
                                    new {id="a",entrant=new {id=100,name="Mirror",participants=new[] {new {player=new {id=900502,gamerTag="Mirror"}}}}},
                                    new {id="b",entrant=new {id=200,name="Mirror",participants=new[] {new {player=new {id=900503,gamerTag="Mirror"}}}}}}}}}}}};
                }
                else if (query.Contains("BracketPlayerProfile",StringComparison.Ordinal))
                {
                    using var body=JsonDocument.Parse(query);
                    int player=body.RootElement.GetProperty("variables").GetProperty("playerId").GetInt32();
                    payload=new {data=new {player=new {id=player,gamerTag="Mirror",user=new {id=player+1000,images=Array.Empty<object>()}}}};
                }
                else if (query.Contains("BracketPlayerHistory",StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref state.BracketHistoryQueries);
                    payload=new {data=new {user=new {events=new {pageInfo=new {total=0,totalPages=0,page=1},nodes=Array.Empty<object>()}}}};
                }
                else if (query.Contains("UserQuery", StringComparison.Ordinal))
                    payload = new { data = new { user = new { id = 900501, name = "Local Newcomer", slug = "user/local-newcomer", player = new { id = 900502, gamerTag = "Local Newcomer" } } } };
                else if (query.Contains("EventEntrants", StringComparison.Ordinal))
                {
                    var child = queryVariables.GetProperty("eventId").GetInt32();
                    state.PlayerIntakes.Enqueue(child);
                    object[] players = child == 900002
                        ? [new { id = 1950700011, participants = new[] { new { id = 1950700012,
                            player = new { id = 1950700013, gamerTag = "Capture entrant" }, user = new { id = 1950700014 } } },
                            standing = new { id = 1950700015, placement = 1, isFinal = true } }]
                        : [];
                    payload = new { data = new { @event = new { id = child, name = "Local bracket",
                        tournament = new { id = 900001, name = "Local Anime Tournament" }, numEntrants = players.Length,
                        entrants = new { nodes = players, pageInfo = new { total = players.Length, totalPages = players.Length,
                            page = 1, perPage = queryVariables.GetProperty("perPage").GetInt32() } } } } };
                }
                else payload = new { data = new { tournaments = new { pageInfo = new { total = 1, totalPages = 1, page = 1, perPage = 10 }, nodes = new[] {
                    new { id = 900001, name = "Local Anime Tournament", countryCode = "US", addrState = "GA", city = "Atlanta",
                        lat = 33.75, lng = -84.39, venueAddress = "1 Test Street, Atlanta, GA 30301", isOnline = false,
                        startAt = now.AddDays(3).ToUnixTimeSeconds(), endAt = now.AddDays(3).AddHours(6).ToUnixTimeSeconds(),
                        registrationClosesAt = now.AddDays(2).ToUnixTimeSeconds(), isRegistrationOpen = true, slug = "tournament/local-anime",
                        events = new[] {
                            new { id = 900002, slug = "tournament/local-anime/event/strive", startAt = state.BracketStart.ToUnixTimeSeconds(), numEntrants = 12, videogame = new { id = 33945 } },
                            new { id = 900003, slug = "tournament/local-anime/event/granblue", startAt = state.BracketStart.AddHours(2).ToUnixTimeSeconds(), numEntrants = 8, videogame = new { id = 48548 } },
                            new { id = 900004, slug = "tournament/local-anime/event/sf6", startAt = state.BracketStart.AddHours(3).ToUnixTimeSeconds(), numEntrants = 24, videogame = new { id = 43868 } }
                        } }
                } } } };
            }
            else throw new InvalidOperationException("Local external-service stub rejected an unexpected destination.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
        }
    }
}


// Only this opt-in local test host can reach live Start.gg. Never load the caller's
// database, Azure, Discord, OAuth or telemetry configuration from the credential file.
public sealed class LiveStartggTransport(string failureFile) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://api.start.gg/gql/alpha")
            throw new InvalidOperationException("Live verification only permits the official Start.gg GraphQL endpoint.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var query = body.RootElement.GetProperty("query").GetString()?.TrimStart();
        if (query == null || !(query.StartsWith("query ", StringComparison.Ordinal) || query.StartsWith('{')))
            throw new InvalidOperationException("Live verification permits read-only GraphQL queries.");
        if (File.Exists(failureFile)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        return await base.SendAsync(request, ct);
    }
}
