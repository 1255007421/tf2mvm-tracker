using System.Text.Json.Serialization;

namespace Tf2MvmTracker.Models;

internal sealed record SightingEntry(long SteamId64, string Nickname, string Map, string Mission, string ServerName,
    DateTimeOffset SeenAt, PlayerTier? LocalTier, string Reason);

internal sealed record SightingUploadResult([property: JsonRequired] int Accepted, [property: JsonRequired] int Skipped, string? Message);
