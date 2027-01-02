using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Models.Events;
namespace SengokuDispatcher.Library.Workflows.Events;

public interface IEventOperations
{
    Task<List<int>> IntakeTournamentData(IntakeEventsByLocationCommand command);
    Task<List<int>> IntakeCountryTournamentData(IntakeEventsByCountryCommand command, CancellationToken cancellationToken);
    Task<List<int>> IntakeOnlineTournamentData(IntakeOnlineEventsCommand command);
    Task<List<int>> IntakeTournamentData(IntakeEventsByLocationCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IntakeTournamentData(command);
    }
    Task<List<int>> IntakeOnlineTournamentData(IntakeOnlineEventsCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IntakeOnlineTournamentData(command);
    }
    Task<int> IntakeTournamentIdData(LinkTournamentByEventIdCommand command);
    Task<int> IntakeTournamentIdData(LinkTournamentByEventIdCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IntakeTournamentIdData(command);
    }
    Task<int> IntakeEventsByGameId(IntakeEventsByGameIdCommand command);
    Task<int> IntakeTournamentsByLinkId(int[] tournamentLinks);
    Task<bool> SendTournamentLinkEventMessage(int eventLinkId);
    Task<bool> SendEventIntakeLocationMessage(IntakeEventsByLocationCommand command);
    Task<bool> SendEventIntakeCountryMessage(IntakeEventsByCountryCommand command);
    Task<bool> UpdateEventData(UpdateEventCommand command);
    Task<string> IntakeNewRegion(AddressData addressData);
    Task<bool> SendEventIntakeOnlineMessage(IntakeOnlineEventsCommand eventCmd);
}
