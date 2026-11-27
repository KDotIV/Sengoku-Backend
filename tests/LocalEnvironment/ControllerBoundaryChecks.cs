using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SengokuDispatcher.Library.DiscordServices;
using SengokuDispatcher.Library.Workflows.Events;
using SengokuDispatcher.Library.Workflows.Players;
using SengokuProvider.API.Controllers;
using SengokuProvider.Library.Models.Events;
using SengokuProvider.Library.Models.Orgs;
using SengokuProvider.Library.Models.Players;
using SengokuProvider.Library.Services.Common;
using SengokuProvider.Library.Services.Events;
using SengokuProvider.Library.Services.Orgs;
using SengokuProvider.Library.Services.Players;
using DispatcherInsights = SengokuDispatcher.API.Controllers.ExclusiveInsightsController;

namespace LocalEnvironment;

static class ControllerBoundaryChecks
{
    public static async Task Run()
    {
        var calls = 0;
        var failure = new InvalidOperationException("Synthetic private database detail that must stay in logs.");
        T Failing<T>() where T : class => BoundaryProxy.For<T>(() => { calls++; throw failure; });
        var eventLog = new CapturingLogger<EventController>();
        var playerLog = new CapturingLogger<PlayerController>();
        var orgLog = new CapturingLogger<OrganizerController>();
        var dispatcherLog = new CapturingLogger<DispatcherInsights>();
        var commands = new CommandProcessor();
        var events = new EventController(eventLog, Failing<IEventOperations>(), Failing<IEventQueryService>(), Failing<IOrganizerQueryService>(), commands);
        var players = new PlayerController(playerLog, Failing<IPlayerOperations>(), Failing<IPlayerQueryService>(), commands);
        var organizers = new OrganizerController(orgLog, Failing<IEventQueryService>(), Failing<IOrganizerQueryService>(), Failing<IOrganizerIntakeService>(), commands);
        var manager = new EventListenerManager(NullLogger<EventListenerManager>.Instance, Failing<ISocketEngine>(), Failing<IDiscordRegistry>());
        var insights = new DispatcherInsights(dispatcherLog, manager, Failing<ICustomerReportService>(), commands) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        async Task SafeFailure(Func<Task<IActionResult>> action)
        {
            var before = calls;
            var response = await action() as ObjectResult;
            Check(calls == before + 1, "valid request reaches its service");
            Check(response?.StatusCode == 500 && Equals(response.Value, "The request could not be completed."), "generic 500 string response");
        }

        await SafeFailure(() => events.IntakeTournamentsByLocation(new() { PerPage = 1, StateCode = "GA", StartDate = 1, EndDate = 2 }));
        await SafeFailure(() => events.IntakeTournamentsByGameIds(new() { Page = 1, StateCode = "GA", StartDate = 1, EndDate = 2, GameIDs = [1], Topic = default }));
        await SafeFailure(() => events.LinkTournamentByEventIdCommand(new() { EventLinkId = 1, Topic = default }));
        await SafeFailure(() => events.QueryEventsByLocation("test", [1]));
        await SafeFailure(() => events.QueryRelatedRegionsById("test"));
        await SafeFailure(() => players.GetRegisteredPlayersByTournamentId([1]));
        await SafeFailure(() => players.IntakePlayersByTournament(new() { TournamentLink = 1 }));
        await SafeFailure(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test", PerPage = 1 }));
        await SafeFailure(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test" }));
        await SafeFailure(() => players.GetPlayerStandingsByPlayerId(new() { PlayerId = 1 }));
        await SafeFailure(() => players.GetTournamentCardsByPlayerIDs([1]));
        await SafeFailure(() => players.GetBracketPathByPlayerId(1));
        await SafeFailure(() => organizers.CreateTravelCoOp(CoOp(1)));
        await SafeFailure(() => Task.FromResult(insights.GetDiscordGuilds(Failing<IDiscordRegistry>())));
        await SafeFailure(() => insights.GetRolesByGuildId(1));
        await SafeFailure(() => insights.GetCustomersDataByGuildId(1));
        var logged = eventLog.Exceptions.Concat(playerLog.Exceptions).Concat(orgLog.Exceptions).Concat(dispatcherLog.Exceptions).ToArray();
        Check(logged.Length == calls && logged.All(exception => ReferenceEquals(exception, failure)), "original exceptions retained in server logs");

        async Task Rejected(Func<Task<IActionResult>> action)
        {
            var before = calls;
            var response = await action() as BadRequestObjectResult;
            Check(calls == before, "invalid command never reaches a service");
            Check(Equals(response?.Value, "BadRequest: Validation failed"), "existing validation response preserved");
        }

        await Rejected(() => events.IntakeTournamentsByLocation(new() { PerPage = 0, StateCode = "GA", StartDate = 1, EndDate = 2 }));
        await Rejected(() => events.IntakeNewRegion(new() { RegionId = "" }));
        await Rejected(() => events.IntakeTournamentsByGameIds(new() { Page = 0, StateCode = "GA", StartDate = 1, EndDate = 2, GameIDs = [1], Topic = default }));
        await Rejected(() => events.LinkTournamentByEventIdCommand(new() { EventLinkId = 0, Topic = default }));
        await Rejected(() => events.QueryEventsByLocation("test", [1], perPage: 0));
        await Rejected(() => players.IntakePlayersByTournament(new() { TournamentLink = 0 }));
        await Rejected(() => players.GetPlayerStandingsByPlayerId(new() { PlayerId = 0 }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 0, GamerTag = "test" }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = " " }));
        await Rejected(() => players.OnboardPreviousTournamentDataByPlayer(new() { PlayerId = 1, GamerTag = "test", PerPage = -1 }));
        await Rejected(() => organizers.CreateTravelCoOp(CoOp(0)));
        var callsBeforeUnsupported = calls;
        Check(await events.IntakeNewRegion(new() { RegionId = "test" }) is ObjectResult {
            StatusCode: 501, Value: "Region intake by ID is not implemented." }, "unfinished region intake is explicit");
        Check(await events.GetCurrentBracketQueueByTournamentId(1) is ObjectResult {
            StatusCode: 501, Value: "Bracket queue lookup is not implemented." }, "unfinished bracket queue is explicit");
        Check(await events.GetCurrentBracketQueueByTournamentId(0) is BadRequestObjectResult, "invalid bracket queue ID still returns 400");
        Check(calls == callsBeforeUnsupported, "unfinished endpoints do not call services");
        Console.WriteLine("PASS Provider/Dispatcher generic 500 responses, retained exception logs and invalid commands blocked before services");
    }

    private static CreateTravelCoOpCommand CoOp(int userId) => new() {
        OperationName = "test", UserId = userId, UserName = "test", FundingGoal = 10, CurrentItems = [], CollabUserIds = []
    };

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL controller boundary: " + name);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<Exception> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception != null) Exceptions.Add(exception);
        }
    }
}

public class BoundaryProxy : DispatchProxy
{
    private Func<object?> handler = null!;
    public static T For<T>(Func<object?> action) where T : class
    {
        var proxy = Create<T, BoundaryProxy>();
        ((BoundaryProxy)(object)proxy).handler = action;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => handler();
}
