using System.Globalization;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Models;

public sealed record TeammateRecord(
    long SteamId64, string Nickname, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
    int MatchCount, string LastMap, bool IsFriend = false)
{
    public string MapSummary { get; init; } = LastMap;
    public MissionDifficulty RecentDifficulty { get; init; } = MissionDifficulty.None;
    public string RecentDifficultyLabel => MissionNameFormatter.GetDifficultyLabel(RecentDifficulty);
    public bool HasRecentDifficulty => RecentDifficulty != MissionDifficulty.None;
    public PlayerRatingSummary? Rating { get; init; }
    public PlayerTier DisplayTier => Rating?.DisplayTier ?? PlayerTier.None;
    public string DisplayTierLabel => Rating?.DisplayTierLabel ?? "";
    public string TierTooltip => Rating?.TierTooltip ?? "";
    public string EffectiveReason => Rating?.EffectiveReason ?? "";
    public string RatingSourceLabel => Rating?.RatingSourceLabel ?? "";
    public DateTime? RatingUpdatedLocal => Rating?.RatingUpdatedAt?.LocalDateTime;
    public string ProfileUrl => "https://steamcommunity.com/profiles/" + SteamId64.ToString(CultureInfo.InvariantCulture);
    public string SteamUrl => "steam://url/SteamIDPage/" + SteamId64.ToString(CultureInfo.InvariantCulture);
    public DateTime FirstSeenLocal => FirstSeen.LocalDateTime;
    public DateTime LastSeenLocal => LastSeen.LocalDateTime;
    public string DailyTimeRange => FormattableString.Invariant($"{FirstSeenLocal:HH:mm} – {LastSeenLocal:HH:mm}");
}
