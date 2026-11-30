using System.Globalization;

namespace Tf2MvmTracker.Models;

public sealed record TeammateRecord(
    long SteamId64, string Nickname, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
    int MatchCount, string LastMap, bool IsFriend = false)
{
    public string MapSummary { get; init; } = LastMap;
    public string ProfileUrl => "https://steamcommunity.com/profiles/" + SteamId64.ToString(CultureInfo.InvariantCulture);
    public string SteamUrl => "steam://url/SteamIDPage/" + SteamId64.ToString(CultureInfo.InvariantCulture);
    public DateTime FirstSeenLocal => FirstSeen.LocalDateTime;
    public DateTime LastSeenLocal => LastSeen.LocalDateTime;
    public string DailyTimeRange => FormattableString.Invariant($"{FirstSeenLocal:HH:mm} – {LastSeenLocal:HH:mm}");
}
