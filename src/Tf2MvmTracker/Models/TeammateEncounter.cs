using System.Globalization;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Models;

public sealed record TeammateEncounter(
    long SessionId,
    string Map,
    string Mission,
    string ServerName,
    DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt)
{
    public DateTime StartedLocal => StartedAt.LocalDateTime;
    public DateTime LastSeenLocal => LastSeenAt.LocalDateTime;
    public string MissionDisplay => MissionNameFormatter.Format(Map, Mission);
    public ParsedMission ParsedMission => MissionNameFormatter.Parse(Map, Mission);
    public MissionDifficulty Difficulty => ParsedMission.Difficulty;
    public string DifficultyLabel => ParsedMission.DifficultyLabel;
    public bool HasDifficulty => Difficulty != MissionDifficulty.None;
    public string MissionCleanTitle => ParsedMission.CleanTitle;
    public string ServerDisplay => string.IsNullOrWhiteSpace(ServerName) ? "—" : ServerName;

    public string TimeRange
    {
        get
        {
            var start = StartedLocal;
            var end = LastSeenLocal;
            if (end <= start.AddMinutes(1))
                return start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (start.Date == end.Date)
                return $"{start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} – {end.ToString("HH:mm", CultureInfo.InvariantCulture)}";
            return $"{start.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} – {end.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        }
    }

    public string TimeTooltip =>
        $"{StartedLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} 至 {LastSeenLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}";
}
