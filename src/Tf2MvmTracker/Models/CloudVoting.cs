using System.Text.Json.Serialization;

namespace Tf2MvmTracker.Models;

internal sealed record CloudClientIdentity([property: JsonRequired] long Id,
    [property: JsonRequired] string Username, [property: JsonRequired] string DisplayName, long? SteamId64,
    [property: JsonRequired] IReadOnlyList<string> Roles, [property: JsonRequired] bool CanVote);

internal enum CloudVoteDirection { Positive, Negative }

internal sealed record CloudVoteRequest(long SteamId64, string Nickname, CloudVoteDirection Direction,
    string Reason, int? ExpiresInDays);

internal sealed record CloudVoteResult([property: JsonRequired] long Version);

internal sealed record CloudBatchVoteResult([property: JsonRequired] int Submitted,
    [property: JsonRequired] long Version);

internal sealed record CloudObservationPeriod(int Days, string Label)
{
    public static IReadOnlyList<CloudObservationPeriod> Choices { get; } =
        [new(0, "永久"), new(30, "30 天"), new(90, "90 天"), new(180, "180 天")];
}
