using System.Text.Json.Serialization;

namespace Tf2MvmTracker.Models;

internal sealed record CloudClientIdentity([property: JsonRequired] long Id,
    [property: JsonRequired] string Username, [property: JsonRequired] string DisplayName, long? SteamId64,
    [property: JsonRequired] IReadOnlyList<string> Roles, [property: JsonRequired] bool CanVote);

internal enum CloudVoteDirection { Positive, Negative }

internal sealed record CloudVoteRequest(long SteamId64, string Nickname, CloudVoteDirection Direction,
    string Reason, int? ExpiresInDays);

internal sealed record CloudVoteResult([property: JsonRequired] long Version);
