using SengokuProvider.Library.Models.Common;

namespace SengokuProvider.Library.Models.Events
{
    public class EventData
    {
        public int Id { get; set; }
        public string EventName { get; set; } = string.Empty;
        public string EventDescription { get; set; } = string.Empty;
        public string? Region { get; set; }
        public string? City { get; set; }
        public string? AddrState { get; set; }
        public string? CountryCode { get; set; }
        public int? AddressID { get; set; }
        public int LinkID { get; set; }
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public DateTime? ClosingRegistration { get; set; }
        public bool? IsRegistrationOpen { get; set; }
        public bool? IsOnline { get; set; }
        public bool? HasOfflineEvents { get; set; }
        public string? UrlSlug { get; set; }
        public required DateTime LastUpdate { get; set; }
    }

    public sealed record EventCatalogEntry(EventData Event, AddressData? Address, bool RequiresAddress)
    {
        private static readonly HashSet<string> PlaceholderAddresses = new(StringComparer.OrdinalIgnoreCase)
            { "online", "default", "unknown", "n/a", "null", "none", "tbd" };

        public void Validate()
        {
            ArgumentNullException.ThrowIfNull(Event);
            if (Event.LinkID <= 0 || string.IsNullOrWhiteSpace(Event.EventName) || Event.EventName.Length > 255 ||
                string.IsNullOrWhiteSpace(Event.UrlSlug) || Event.StartTime is not { } start ||
                start <= DateTime.UnixEpoch || Event.LastUpdate <= DateTime.UnixEpoch ||
                Event.EndTime is { } end && end < start)
                throw new ArgumentException("Catalog events require a valid parent identity, name, slug and UTC dates.");

            var requiresAddress = !IsOnlineOnly(Event.IsOnline, Event.HasOfflineEvents);
            if (RequiresAddress != requiresAddress)
                throw new ArgumentException("Address requirements must match the source attendance flags.");
            if (Address is null)
            {
                if (requiresAddress)
                    throw new ArgumentException("In-person or unknown-attendance tournaments require a venue/street address.");
                return;
            }
            ValidateAddress(Address);
        }

        public static bool IsOnlineOnly(bool? isOnline, bool? hasOfflineEvents) =>
            isOnline is true && hasOfflineEvents is false;

        public static bool UsesUnmappedVenueCountry(string? country) =>
            country?.Trim().ToUpperInvariant() is "JP" or "KR";

        public void ValidateOnline()
        {
            Validate();
            if (RequiresAddress)
                throw new ArgumentException("Online intake requires an online-only tournament.");
        }

        public static bool HasVenue(string? value) =>
            !string.IsNullOrWhiteSpace(value) && !PlaceholderAddresses.Contains(value.Trim());

        public static void ValidateAddress(AddressData address)
        {
            ArgumentNullException.ThrowIfNull(address);
            if (!HasVenue(address.Address))
                throw new ArgumentException("A venue/street address is required; placeholder addresses are not accepted.");

            if (address.Latitude is { } latitude && (!double.IsFinite(latitude) || latitude is < -90 or > 90) ||
                address.Longitude is { } longitude && (!double.IsFinite(longitude) || longitude is < -180 or > 180))
                throw new ArgumentException("Venue coordinates must be finite and within latitude/longitude bounds.");
        }
    }
    public sealed record EventCatalogIntakeResult(int Events, int Addresses);
    public sealed record OnlineEventCatalogIntakeResult(int Events);
}
