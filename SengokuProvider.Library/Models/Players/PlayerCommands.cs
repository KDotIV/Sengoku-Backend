using SengokuProvider.Library.Models.Common;

namespace SengokuProvider.Library.Models.Players
{
    public sealed class ResumeBracketProcessingCommand : ICommand
    {
        public Guid OperationId { get; set; }
        public CommandRegistry Topic { get; set; } = CommandRegistry.ResumeBracketProcessing;
        public string? Response { get; set; }
        public bool Validate() => OperationId != Guid.Empty;
    }
    public class GetRegisteredPlayersByTournamentIdCommand : ICommand
    {
        public required int TournamentLink { get; set; }
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }

        public bool Validate()
        {
            if (TournamentLink > 0) return true;
            return false;
        }
    }
    public class OnboardBracketPathByBracketSlug : ICommand
    {
        public required string BracketSlug { get; set; }
        public required int PlayerId { get; set; }
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }
        public bool Validate()
        {
            if (!string.IsNullOrEmpty(BracketSlug) && PlayerId > 0)
                return true;
            return false;
        }
    }
    public class IntakePlayersByTournamentCommand : ICommand
    {
        public required int TournamentLink { get; set; }
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }

        public bool Validate()
        {
            if (TournamentLink > 0)
                return true;
            return false;
        }
    }
    public class OnboardPlayerDataCommand : ICommand
    {
        public required int PlayerId { get; set; }
        public required string GamerTag { get; set; }
        public int PerPage { get; set; }
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }

        public bool Validate()
        {
            // Preserve the existing zero/omitted page-size contract used by queued intake.
            return PlayerId > 0 && !string.IsNullOrWhiteSpace(GamerTag) && PerPage >= 0;
        }
    }
    [Obsolete("Use IntakePlayersByTournamentCommand for supported player intake.")]
    public class IntakePlayerDataCommand : ICommand
    {
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }

        public bool Validate()
        {
            throw new NotImplementedException();
        }
    }
    public class GetPlayerStandingsCommand : ICommand
    {
        public required int PlayerId { get; set; }
        public string? PlayerName { get; set; }
        public string? Filter { get; set; }
        public string? Sort { get; set; }
        public CommandRegistry Topic { get; set; }
        public string? Response { get; set; }

        public bool Validate()
        {
            if (PlayerId > 0) return true;
            else return false;
        }
    }
}
