namespace SengokuProvider.Library.Models.Events
{
    public class TournamentData
    {
        public required int Id { get; set; }
        public required string UrlSlug { get; set; }
        public int GameId { get; set; }
        public string[]? SocialLinks { get; set; }
        public string? MatcherinoSlug { get; set; }
        public string[]? ViewershipUrls { get; set; }
        public int[]? PlayerIDs { get; set; }
        public required int EventId { get; set; }
        public int EntrantsNum { get; set; }
        public DateTime? StartTimeUtc { get; set; }
        public required DateTime LastUpdated { get; set; }

        public void ValidateForIntake()
        {
            if (Id <= 0 || EventId <= 0 || GameId <= 0 || string.IsNullOrWhiteSpace(UrlSlug) ||
                LastUpdated <= DateTime.UnixEpoch || EntrantsNum < 0)
                throw new ArgumentException("Child tournament intake requires valid identity, parent, game, slug and update metadata.");
        }
    }
}
