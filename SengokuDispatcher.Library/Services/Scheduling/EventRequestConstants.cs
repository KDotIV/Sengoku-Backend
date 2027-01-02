using Microsoft.Extensions.Configuration;

namespace SengokuDispatcher.Library.Services.Scheduling
{
    public static class EventRequestConstants
    {
        public const int LookbackDays = 2;
        public const int LookaheadDays = 14;

        public static IReadOnlyList<string> VenueCountries { get; } = ["JP", "KR"];
        public static IReadOnlyList<int> VenueGameIds { get; } =
            [114292, 73221, 48548, 33945, 107706, 43868, 49783, 18];

        public static bool CountryEnabled(IConfiguration? configuration, string country) =>
            VenueCountries.Contains(country) &&
            bool.TryParse(configuration?[$"Dispatcher:CountryDiscovery:{country}"], out var enabled) && enabled;

        public static string[] StateCodes =
        [
            "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "FL", "GA", "HI", "ID",
            "IL", "IN", "IA", "KS", "KY", "LA", "ME", "MD", "MA", "MI", "MN", "MS",
            "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC", "ND", "OH", "OK",
            "OR", "PA", "RI", "SC", "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV",
            "WI", "WY"
        ];
        public static string[] Filters = ["addrState: $state"];
        public static string[] VariableDefinitions = ["$perPage: Int", "$state: String!"];
        public static int[] GameIDs =
        [
            49783, 48599, 48548, 43868, 41040, 36963, 33945, 22406, 22107, 10838,
            9690, 8681, 5836, 4985, 3742, 1144, 610, 287, 18, 36, 37, 64423, 73221, 107706, 114292
        ];
    }
}
