using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store
{
    private const int BackupSchema = 1;
    private static readonly JsonSerializerOptions TransferJson = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public IResult Export(string? session, string? format, string? scope) =>
        Authenticated(session, Managers | Role.Admin, (db, _, now) =>
        {
            switch (format, scope)
            {
                case ("json", "backup"):
                    return JsonDownload(ReadBackup(db, now), "tf2mvm-backup.json");
                case ("json", null or "snapshot"):
                    ProcessExpiredVotes(db, now);
                    return JsonDownload(ReadSnapshot(db), "tf2mvm-snapshot.json");
                case ("csv", null or "snapshot"):
                    ProcessExpiredVotes(db, now);
                    return CsvDownload(ReadRatings(db));
                default:
                    throw new ApiFailure(400, "请选择备份 JSON、快照 JSON 或快照 CSV。");
            }
        });

    private static IResult JsonDownload<T>(T payload, string name) =>
        Results.File(JsonSerializer.SerializeToUtf8Bytes(payload, TransferJson), "application/json; charset=utf-8", name);

    private static IResult CsvDownload(IEnumerable<(TierItem Item, bool IsOverride)> ratings)
    {
        var csv = new StringBuilder("\uFEFFSteamId64,Nickname,Tier,Reason,PositiveWeight,NegativeWeight,NetScore,VoteCount,Source,UpdatedAt\r\n");
        foreach (var (item, isOverride) in ratings)
        {
            var fields = new[]
            {
                Input.SteamId(item.SteamId64), item.Nickname, item.Tier.ToString(), item.Reason,
                item.PositiveWeight.ToString(CultureInfo.InvariantCulture),
                item.NegativeWeight.ToString(CultureInfo.InvariantCulture),
                item.NetScore.ToString(CultureInfo.InvariantCulture),
                item.VoteCount.ToString(CultureInfo.InvariantCulture), isOverride ? "Override" : "Votes",
                item.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)
            };
            csv.AppendJoin(',', fields.Select(CsvCell)).Append("\r\n");
        }
        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "tf2mvm-snapshot.csv");
    }

    private static string CsvCell(string value)
    {
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' ||
            value.FirstOrDefault() is '\t' or '\r' or '\n')
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n', '\t']) < 0
            ? value
            : "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static RatingBackup ReadBackup(Queries db, long now)
    {
        var players = db.All("""
            SELECT p.steam_id, p.nickname, p.pinned_reason, p.override_tier, p.override_reason,
                a.username, a.steam_id, p.override_at, p.updated_at, p.latest_sighting_id
            FROM players_pool p LEFT JOIN accounts a ON a.id = p.override_by ORDER BY p.steam_id
            """, row => new BackupPlayer(row.GetInt64(0), row.GetString(1), row.GetString(2),
                row.IsDBNull(3) ? null : Enum.Parse<Tier>(row.GetString(3)), row.GetString(4),
                row.IsDBNull(5) ? null : ReadBackupAccount(row, 5), ReadNullableLong(row, 7),
                row.GetInt64(8), ReadNullableLong(row, 9)));
        var votes = db.All("""
            SELECT v.steam_id, a.username, a.steam_id, v.direction, v.reason, v.updated_at, v.expires_at,
                v.revoked, v.expired_processed, v.sighting_id, v.map, v.mission
            FROM votes v JOIN accounts a ON a.id = v.account_id ORDER BY v.steam_id, a.id
            """, row => new BackupVote(row.GetInt64(0), ReadBackupAccount(row, 1), Enum.Parse<Direction>(row.GetString(3)),
                row.GetString(4), row.GetInt64(5), ReadNullableLong(row, 6), row.GetBoolean(7), row.GetBoolean(8),
                ReadNullableLong(row, 9), row.GetString(10), row.GetString(11)));
        var sightings = db.All("""
            SELECT s.id, a.username, a.steam_id, s.steam_id, s.reporter_steam_id, s.nickname, s.map, s.mission,
                s.server_name, s.seen_at, s.local_tier, s.local_reason
            FROM sightings s JOIN accounts a ON a.id = s.account_id
            JOIN players_pool p ON p.steam_id = s.steam_id ORDER BY s.id
            """, row => new BackupSighting(row.GetInt64(0), ReadBackupAccount(row, 1), row.GetInt64(3), row.GetInt64(4),
                row.GetString(5), row.GetString(6), row.GetString(7), row.GetString(8), row.GetInt64(9),
                row.IsDBNull(10) ? null : row.GetString(10), row.GetString(11)));
        return new RatingBackup(BackupSchema, DateTimeOffset.FromUnixTimeMilliseconds(now), GetWeights(db),
            players.ToArray(), votes.ToArray(), sightings.ToArray());
    }

    private static BackupAccount ReadBackupAccount(SqliteDataReader row, int index) =>
        new(row.GetString(index), ReadNullableLong(row, index + 1));

    private static long? ReadNullableLong(SqliteDataReader row, int index) =>
        row.IsDBNull(index) ? null : row.GetInt64(index);
}
