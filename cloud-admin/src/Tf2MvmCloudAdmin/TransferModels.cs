using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tf2MvmCloudAdmin;

internal sealed record RatingImportRequest(string? Mode, bool DryRun, JsonElement Data)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Package { get; init; }
}

internal sealed record RatingBackup(int SchemaVersion, DateTimeOffset ExportedAt, Weights? Weights,
    BackupPlayer[]? Players, BackupVote[]? Votes, BackupSighting[]? Sightings);

internal sealed record BackupAccount(string Username,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long? SteamId64);

internal sealed record BackupPlayer(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long SteamId64,
    string Nickname, string PinnedReason, Tier? OverrideTier, string OverrideReason,
    BackupAccount? OverrideBy, long? OverrideAt, long UpdatedAt, long? LatestSightingId);

internal sealed record BackupVote(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long SteamId64,
    BackupAccount Account, [property: JsonRequired] Direction Direction, string Reason, long UpdatedAt,
    long? ExpiresAt, bool Revoked, bool ExpiredProcessed, long? SightingId, string Map, string Mission);

internal sealed record BackupSighting(long Id, BackupAccount Account,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long SteamId64,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long ReporterSteamId64,
    string Nickname, string Map, string Mission, string ServerName, long SeenAt, string? LocalTier, string LocalReason);

internal sealed record ExternalRatings(int? Version, ExternalRating[]? Items, ExternalRating[]? Ratings);
internal sealed record ExternalRating(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long SteamId64,
    string? Nickname, Tier? Tier, string? Reason);
