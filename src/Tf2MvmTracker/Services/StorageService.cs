using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed partial class StorageService
{
    private readonly string _connectionString;

    public StorageService(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false
        }.ToString();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS players (
                steamid64 INTEGER PRIMARY KEY, nickname TEXT NOT NULL, first_seen INTEGER NOT NULL,
                last_seen INTEGER NOT NULL, match_count INTEGER NOT NULL, last_map TEXT NOT NULL,
                is_friend INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS sessions (
                id INTEGER PRIMARY KEY, server_key TEXT NOT NULL, map TEXT NOT NULL,
                started_at INTEGER NOT NULL, last_seen_at INTEGER NOT NULL,
                mission TEXT NOT NULL DEFAULT '', hostname TEXT NOT NULL DEFAULT '',
                is_closed INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS session_players (
                session_id INTEGER NOT NULL REFERENCES sessions(id),
                steamid64 INTEGER NOT NULL REFERENCES players(steamid64),
                PRIMARY KEY (session_id, steamid64)
            );
            CREATE TABLE IF NOT EXISTS session_server_keys (
                session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                server_key TEXT NOT NULL,
                PRIMARY KEY (session_id, server_key)
            );
            CREATE INDEX IF NOT EXISTS session_players_by_player ON session_players(steamid64, session_id);
            """;
        command.ExecuteNonQuery();
        command.CommandText = RatingSchema;
        command.ExecuteNonQuery();
        EnsureColumns(transaction, "sessions", ("mission", "TEXT NOT NULL DEFAULT ''"),
            ("hostname", "TEXT NOT NULL DEFAULT ''"), ("is_closed", "INTEGER NOT NULL DEFAULT 0"));
        EnsureColumns(transaction, "players", ("is_friend", "INTEGER NOT NULL DEFAULT 0"));
        transaction.Commit();
    }

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public IReadOnlyList<TeammateRecord> ReadPlayers(IReadOnlySet<long>? steamFriends = null) =>
        AttachRatings(ReadPlayersWhere("match_count > 0", steamFriends, includeDifficulty: true));

    internal IReadOnlyList<TeammateRecord> ReadCurrentPlayers(CurrentMatch match, IReadOnlySet<long>? steamFriends = null)
    {
        if (match.Players.Count == 0)
            return [];

        var ids = string.Join(",", match.Players.Select(p => p.SteamId64.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var saved = ReadPlayersWhere($"steamid64 IN ({ids})", steamFriends).ToDictionary(p => p.SteamId64);
        return AttachRatings(match.Players.Select(p =>
        {
            var record = saved.GetValueOrDefault(p.SteamId64);
            return new TeammateRecord(p.SteamId64, p.Nickname, p.FirstSeen, p.LastSeen,
                record?.MatchCount ?? 0, match.Map, steamFriends?.Contains(p.SteamId64) == true);
        }).ToList());
    }

    private IReadOnlyList<TeammateRecord> ReadPlayersWhere(string condition, IReadOnlySet<long>? steamFriends,
        bool includeDifficulty = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var latestSession = includeDifficulty ? """
            LEFT JOIN sessions recent ON recent.id = (
                SELECT s.id FROM session_players sp JOIN sessions s ON s.id = sp.session_id
                WHERE sp.steamid64 = p.steamid64
                ORDER BY s.last_seen_at DESC, s.id DESC LIMIT 1
            )
            """ : "";
        var missionColumns = includeDifficulty ? ", recent.map, recent.mission" : "";
        command.CommandText = $"""
            SELECT p.steamid64, p.nickname, p.first_seen, p.last_seen, p.match_count, p.last_map{missionColumns}
            FROM players p {latestSession} WHERE {condition} ORDER BY p.last_seen DESC, p.steamid64;
            """;
        using var reader = command.ExecuteReader();
        var players = new List<TeammateRecord>();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            players.Add(new TeammateRecord(id, reader.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                reader.GetInt32(4), reader.GetString(5), steamFriends?.Contains(id) == true)
            {
                RecentDifficulty = includeDifficulty && !reader.IsDBNull(7)
                    ? MissionNameFormatter.Parse(reader.GetString(6), reader.GetString(7)).Difficulty
                    : MissionDifficulty.None
            });
        }

        return players;
    }

    public DailyRoster ReadPlayersByDate(DateOnly localDate, IReadOnlySet<long>? steamFriends = null)
    {
        var start = LocalMidnight(localDate);
        var end = localDate == DateOnly.MaxValue ? DateTimeOffset.MaxValue : LocalMidnight(localDate.AddDays(1));
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.steamid64, p.nickname, s.id, s.map, s.mission,
                   s.hostname, s.server_key, s.started_at, s.last_seen_at
            FROM sessions s JOIN session_players sp ON sp.session_id = s.id
            JOIN players p ON sp.steamid64 = p.steamid64
            WHERE s.started_at < $end AND s.last_seen_at >= $start AND p.match_count > 0
            ORDER BY s.last_seen_at DESC, s.id DESC;
            """;
        command.Parameters.AddWithValue("$start", start.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$end", end.ToUnixTimeMilliseconds() + (localDate == DateOnly.MaxValue ? 1 : 0));
        using var reader = command.ExecuteReader();
        var teammates = new Dictionary<long, (string Name, bool IsFriend, List<TeammateEncounter> Encounters)>();
        while (reader.Read())
        {
            var id = reader.GetInt64(0);
            if (!teammates.TryGetValue(id, out var player))
            {
                player = (reader.GetString(1), steamFriends?.Contains(id) == true, []);
                teammates.Add(id, player);
            }
            var encounter = ReadEncounter(reader, 2);
            player.Encounters.Add(encounter with
            {
                StartedAt = encounter.StartedAt < start ? start : encounter.StartedAt,
                LastSeenAt = encounter.LastSeenAt >= end ? end.AddMilliseconds(-1) : encounter.LastSeenAt
            });
        }

        var players = teammates.Select(pair =>
        {
            var (name, friend, encounters) = pair.Value;
            return new TeammateRecord(pair.Key, name, encounters.Min(e => e.StartedAt),
                encounters.Max(e => e.LastSeenAt), encounters.Count, encounters[0].Map, friend)
            {
                MapSummary = string.Join(" · ", encounters.Select(e => $"{e.Map} / {e.MissionDisplay}").Distinct()),
                RecentDifficulty = encounters.Max(e => e.Difficulty)
            };
        }).ToList();
        return new(AttachRatings(players), teammates.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<TeammateEncounter>)pair.Value.Encounters));
    }

    public IReadOnlyList<DateOnly> ReadRecordedDates()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.started_at, s.last_seen_at FROM sessions s
            WHERE EXISTS (SELECT 1 FROM session_players sp JOIN players p ON sp.steamid64 = p.steamid64
                          WHERE sp.session_id = s.id AND p.match_count > 0);
            """;
        using var reader = command.ExecuteReader();
        var dates = new HashSet<DateOnly>();
        while (reader.Read())
        {
            var first = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)).LocalDateTime);
            var last = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)).LocalDateTime);
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                dates.Add(day);
                if (day == last)
                    break;
            }
        }
        return dates.OrderDescending().ToList();
    }

    private static DateTimeOffset LocalMidnight(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        var zone = TimeZoneInfo.Local;
        while (zone.IsInvalidTime(midnight))
            midnight = midnight.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight).Max() : zone.GetUtcOffset(midnight);
        return new DateTimeOffset(Math.Clamp(midnight.Ticks - offset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks),
            TimeSpan.Zero);
    }

    public IReadOnlyList<TeammateEncounter> ReadEncounters(long steamId64)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.map, s.mission, s.hostname, s.server_key, s.started_at, s.last_seen_at
            FROM session_players sp
            INNER JOIN sessions s ON s.id = sp.session_id
            WHERE sp.steamid64 = $id
            ORDER BY s.last_seen_at DESC, s.id DESC;
            """;
        command.Parameters.AddWithValue("$id", steamId64);
        using var reader = command.ExecuteReader();
        var list = new List<TeammateEncounter>();
        while (reader.Read())
            list.Add(ReadEncounter(reader, 0));

        return list;
    }

    public IReadOnlyDictionary<long, IReadOnlyList<TeammateEncounter>> ReadAllEncounters()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sp.steamid64, s.id, s.map, s.mission, s.hostname, s.server_key, s.started_at, s.last_seen_at
            FROM session_players sp
            INNER JOIN sessions s ON s.id = sp.session_id
            ORDER BY s.last_seen_at DESC, s.id DESC;
            """;
        using var reader = command.ExecuteReader();
        var map = new Dictionary<long, List<TeammateEncounter>>();
        while (reader.Read())
        {
            var sid = reader.GetInt64(0);
            if (!map.TryGetValue(sid, out var list))
            {
                list = [];
                map[sid] = list;
            }

            list.Add(ReadEncounter(reader, 1));
        }

        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<TeammateEncounter>)pair.Value);
    }

    private static TeammateEncounter ReadEncounter(SqliteDataReader reader, int column)
    {
        var host = reader.GetString(column + 3);
        return new(reader.GetInt64(column), reader.GetString(column + 1), reader.GetString(column + 2),
            string.IsNullOrWhiteSpace(host) ? reader.GetString(column + 4) : host,
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column + 5)),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column + 6)));
    }

    public void ClearAll()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM session_players;
            DELETE FROM sessions;
            DELETE FROM players;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public bool DeletePlayer(long steamId64)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var deleteLinks = connection.CreateCommand();
        deleteLinks.Transaction = transaction;
        deleteLinks.CommandText = "DELETE FROM session_players WHERE steamid64 = $id;";
        deleteLinks.Parameters.AddWithValue("$id", steamId64);
        deleteLinks.ExecuteNonQuery();

        using var deletePlayer = connection.CreateCommand();
        deletePlayer.Transaction = transaction;
        deletePlayer.CommandText = "DELETE FROM players WHERE steamid64 = $id;";
        deletePlayer.Parameters.AddWithValue("$id", steamId64);
        var removed = deletePlayer.ExecuteNonQuery() > 0;

        using var pruneSessions = connection.CreateCommand();
        pruneSessions.Transaction = transaction;
        pruneSessions.CommandText = "DELETE FROM sessions WHERE id NOT IN (SELECT DISTINCT session_id FROM session_players);";
        pruneSessions.ExecuteNonQuery();

        transaction.Commit();
        return removed;
    }

    private static void EnsureColumns(SqliteTransaction transaction, string table, params (string Name, string Type)[] columns)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = transaction.Connection!.CreateCommand())
        {
            pragma.Transaction = transaction;
            pragma.CommandText = $"PRAGMA table_info({table});";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                existing.Add(reader.GetString(1));
        }

        foreach (var (name, type) in columns)
        {
            if (existing.Contains(name))
                continue;
            using var alter = transaction.Connection!.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {type};";
            alter.ExecuteNonQuery();
        }
    }
}
