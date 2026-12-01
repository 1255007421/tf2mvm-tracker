using System.Globalization;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed partial class StorageService
{
    private const string RatingSchema = """
        CREATE TABLE IF NOT EXISTS local_ratings (
            steamid64 INTEGER PRIMARY KEY, nickname TEXT NOT NULL DEFAULT '', tier INTEGER NOT NULL,
            reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS cloud_ratings (
            steamid64 INTEGER PRIMARY KEY, nickname TEXT NOT NULL DEFAULT '', tier INTEGER NOT NULL,
            reason TEXT NOT NULL DEFAULT '', positive_weight REAL NOT NULL DEFAULT 0,
            negative_weight REAL NOT NULL DEFAULT 0, net_score REAL NOT NULL DEFAULT 0,
            vote_count INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS cloud_sync_meta (
            key TEXT PRIMARY KEY, value TEXT NOT NULL
        );
        """;

    public void UpsertLocalRating(long steamId64, string nickname, PlayerTier tier, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = LocalUpsert(transaction, """
            ON CONFLICT(steamid64) DO UPDATE SET nickname=excluded.nickname, tier=excluded.tier,
                reason=excluded.reason, updated_at=MAX(local_ratings.updated_at, excluded.updated_at)
            """);
        BindLocalRating(command, new(steamId64, nickname, tier, reason, now, now));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public bool DeleteLocalRating(long steamId64)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM local_ratings WHERE steamid64 = $id;";
        command.Parameters.AddWithValue("$id", steamId64);
        return command.ExecuteNonQuery() != 0;
    }

    internal (int Added, int Updated, int Skipped) MergeLocalRatings(IEnumerable<LocalRating> ratings)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = LocalUpsert(transaction, """
            ON CONFLICT(steamid64) DO UPDATE SET nickname=excluded.nickname, tier=excluded.tier,
                reason=excluded.reason, updated_at=excluded.updated_at
            WHERE excluded.updated_at >= local_ratings.updated_at AND
                (excluded.updated_at > local_ratings.updated_at OR excluded.nickname <> local_ratings.nickname OR
                excluded.tier <> local_ratings.tier OR excluded.reason <> local_ratings.reason)
            """);
        using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT 1 FROM local_ratings WHERE steamid64 = $id;";
        var id = exists.Parameters.Add("$id", SqliteType.Integer);
        int added = 0, updated = 0, skipped = 0;
        foreach (var rating in ratings)
        {
            id.Value = rating.SteamId64;
            var existed = exists.ExecuteScalar() is not null;
            BindLocalRating(command, rating);
            if (command.ExecuteNonQuery() == 0)
                skipped++;
            else if (existed)
                updated++;
            else
                added++;
        }
        transaction.Commit();
        return (added, updated, skipped);
    }

    private static SqliteCommand LocalUpsert(SqliteTransaction transaction, string conflict)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO local_ratings (steamid64, nickname, tier, reason, created_at, updated_at)
            VALUES ($id, $name, $tier, $reason, $created, $updated)
            {conflict};
            """;
        return command;
    }

    private static void BindLocalRating(SqliteCommand command, LocalRating rating)
    {
        if (!PlayerTierHelper.IsLocalTier(rating.Tier))
            throw new ArgumentOutOfRangeException(nameof(rating), "本地评价只接受绿、黄、橙、红。");
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", rating.SteamId64);
        command.Parameters.AddWithValue("$name", rating.Nickname ?? "");
        command.Parameters.AddWithValue("$tier", (int)rating.Tier);
        command.Parameters.AddWithValue("$reason", rating.Reason ?? "");
        command.Parameters.AddWithValue("$created", rating.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$updated", rating.UpdatedAt.ToUnixTimeMilliseconds());
    }

    public IReadOnlyList<LocalRating> ReadLocalRatings()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadLocalRatings(transaction, "");
    }

    public IReadOnlyList<CloudRating> ReadCloudRatings()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadCloudRatings(transaction, "");
    }

    private static List<LocalRating> ReadLocalRatings(SqliteTransaction tx, string filter)
    {
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT steamid64, nickname, tier, reason, created_at, updated_at FROM local_ratings {filter} ORDER BY steamid64;";
        using var reader = command.ExecuteReader();
        var result = new List<LocalRating>();
        while (reader.Read())
            result.Add(new(reader.GetInt64(0), reader.GetString(1), (PlayerTier)reader.GetInt32(2), reader.GetString(3),
                ReadTime(reader, 4), ReadTime(reader, 5)));
        return result;
    }

    private static List<CloudRating> ReadCloudRatings(SqliteTransaction tx, string filter)
    {
        using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            SELECT steamid64, nickname, tier, reason, positive_weight, negative_weight, net_score, vote_count, updated_at
            FROM cloud_ratings {filter} ORDER BY steamid64;
            """;
        using var reader = command.ExecuteReader();
        var result = new List<CloudRating>();
        while (reader.Read())
            result.Add(new(reader.GetInt64(0), reader.GetString(1), (PlayerTier)reader.GetInt32(2), reader.GetString(3),
                reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetInt32(7), ReadTime(reader, 8)));
        return result;
    }

    public Dictionary<long, PlayerRatingSummary> ReadRatingMap() => ReadRatingMapCore("");

    internal Dictionary<long, PlayerRatingSummary> ReadRatingMap(IEnumerable<long> steamIds)
    {
        var ids = string.Join(",", steamIds.Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture)));
        return ids.Length == 0 ? [] : ReadRatingMapCore($"WHERE steamid64 IN ({ids})");
    }

    private Dictionary<long, PlayerRatingSummary> ReadRatingMapCore(string filter)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var rated = ReadLocalRatings(transaction, filter).ToDictionary(rating => rating.SteamId64,
            rating => PlayerTierHelper.ResolveEffectiveDisplay(rating, null));
        foreach (var cloud in ReadCloudRatings(transaction, filter))
            rated[cloud.SteamId64] = PlayerTierHelper.ResolveEffectiveDisplay(rated.GetValueOrDefault(cloud.SteamId64)?.Local, cloud);
        return rated;
    }

    private IReadOnlyList<TeammateRecord> AttachRatings(IReadOnlyList<TeammateRecord> players)
    {
        var ratings = ReadRatingMap(players.Select(player => player.SteamId64));
        return ratings.Count == 0 ? players : players.Select(player => ratings.TryGetValue(player.SteamId64, out var rating)
            ? player with { Rating = rating } : player).ToList();
    }

    public IReadOnlyList<TeammateRecord> ReadRatedTeammates(IReadOnlySet<long>? steamFriends = null,
        IReadOnlySet<long>? excludedSteamIds = null)
    {
        var ratings = ReadRatingMap();
        var players = ReadPlayersWhere("""
            p.steamid64 IN (SELECT steamid64 FROM local_ratings UNION SELECT steamid64 FROM cloud_ratings)
            """, steamFriends).ToDictionary(player => player.SteamId64);
        return ratings
            .Where(pair => excludedSteamIds is null || !excludedSteamIds.Contains(pair.Key))
            .Select(pair =>
        {
            var (id, rating) = pair;
            var localNickname = rating.Local?.Nickname;
            var ratedNickname = string.IsNullOrWhiteSpace(localNickname) ? rating.Cloud?.Nickname : localNickname;
            var player = players.GetValueOrDefault(id) ?? new TeammateRecord(id, "",
                DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0, "", steamFriends?.Contains(id) == true);
            var nickname = !string.IsNullOrWhiteSpace(player.Nickname) ? player.Nickname :
                !string.IsNullOrWhiteSpace(ratedNickname) ? ratedNickname : id.ToString(CultureInfo.InvariantCulture);
            return player with { Nickname = nickname, Rating = rating };
        }).OrderByDescending(player => player.RatingUpdatedLocal).ToList();
    }

    public void ReplaceCloudRatings(long version, DateTimeOffset syncedAt, IReadOnlyList<CloudRating> items) =>
        ApplyCloudSnapshot(version, null, syncedAt, null, items);

    internal void ApplyCloudSnapshot(long version, DateTimeOffset? cloudUpdatedAt, DateTimeOffset syncedAt,
        string? serverUrl, IReadOnlyList<CloudRating> items)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(version);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM cloud_ratings;";
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO cloud_ratings
            (steamid64, nickname, tier, reason, positive_weight, negative_weight, net_score, vote_count, updated_at)
            VALUES ($id, $name, $tier, $reason, $positive, $negative, $score, $votes, $updated);
            """;
        foreach (var item in items)
        {
            if (PlayerTierHelper.RiskPriority(item.Tier) == 0)
                throw new InvalidDataException("云端分级含有未知等级。");
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", item.SteamId64);
            command.Parameters.AddWithValue("$name", item.Nickname ?? "");
            command.Parameters.AddWithValue("$tier", (int)item.Tier);
            command.Parameters.AddWithValue("$reason", item.Reason ?? "");
            command.Parameters.AddWithValue("$positive", item.PositiveWeight);
            command.Parameters.AddWithValue("$negative", item.NegativeWeight);
            command.Parameters.AddWithValue("$score", item.NetScore);
            command.Parameters.AddWithValue("$votes", item.VoteCount);
            command.Parameters.AddWithValue("$updated", item.UpdatedAt.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO cloud_sync_meta (key, value) VALUES ('version', $version), ('synced_at', $synced),
                ('cloud_updated_at', $cloudUpdated), ('server_url', $server), ('checked_at', $checked)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            """;
        command.Parameters.AddWithValue("$version", version.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$synced", EncodeSyncTime(syncedAt));
        command.Parameters.AddWithValue("$cloudUpdated", EncodeSyncTime(cloudUpdatedAt));
        command.Parameters.AddWithValue("$server", serverUrl ?? "");
        command.Parameters.AddWithValue("$checked", EncodeSyncTime(serverUrl is null ? null : syncedAt));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void RecordCloudCheck(DateTimeOffset checkedAt)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO cloud_sync_meta (key, value) VALUES ('checked_at', $checked)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            """;
        command.Parameters.AddWithValue("$checked", EncodeSyncTime(checkedAt));
        command.ExecuteNonQuery();
    }

    private static string EncodeSyncTime(DateTimeOffset? timestamp) =>
        timestamp?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? "";

    public CloudSyncState ReadCloudSyncState()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadCloudSyncState(transaction);
    }

    private static CloudSyncState ReadCloudSyncState(SqliteTransaction transaction)
    {
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT (SELECT value FROM cloud_sync_meta WHERE key = 'version'),
                   (SELECT value FROM cloud_sync_meta WHERE key = 'synced_at'),
                   (SELECT COUNT(*) FROM cloud_ratings),
                   (SELECT value FROM cloud_sync_meta WHERE key = 'cloud_updated_at'),
                   NULLIF((SELECT value FROM cloud_sync_meta WHERE key = 'server_url'), ''),
                   (SELECT value FROM cloud_sync_meta WHERE key = 'checked_at');
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var version = reader.IsDBNull(0) ? 0 : long.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
        return new(version, ReadSyncTime(reader, 1), reader.GetInt32(2), ReadSyncTime(reader, 3),
            reader.IsDBNull(4) ? null : reader.GetString(4), ReadSyncTime(reader, 5));
    }

    private static DateTimeOffset? ReadSyncTime(SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) || reader.GetString(column).Length == 0 ? null :
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(reader.GetString(column), CultureInfo.InvariantCulture));

    private static DateTimeOffset ReadTime(SqliteDataReader reader, int column) =>
        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column));
}
