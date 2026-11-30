namespace Tf2MvmTracker.Models;

public sealed record CurrentTeammate(long SteamId64, string Nickname, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

public sealed record CurrentMatch(
    string Map, string Mission, int? Wave, int? WaveTotal, bool IsW666,
    DateTimeOffset StartedAt, long? SessionId, IReadOnlyList<CurrentTeammate> Players, bool WaitingForWave = false)
{
    public bool IsQualified => SessionId.HasValue;
    public string ServerKey { get; init; } = "";
    public string ServerName { get; init; } = "";
}

public sealed record DailyRoster(
    IReadOnlyList<TeammateRecord> Players,
    IReadOnlyDictionary<long, IReadOnlyList<TeammateEncounter>> Encounters);
