using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class StorageService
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
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS players (
                steamid64 INTEGER PRIMARY KEY, nickname TEXT NOT NULL, first_seen INTEGER NOT NULL,
                last_seen INTEGER NOT NULL, match_count INTEGER NOT NULL, last_map TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sessions (
                id INTEGER PRIMARY KEY, server_key TEXT NOT NULL, map TEXT NOT NULL,
                started_at INTEGER NOT NULL, last_seen_at INTEGER NOT NULL,
                mission TEXT NOT NULL DEFAULT '', hostname TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS session_players (
                session_id INTEGER NOT NULL REFERENCES sessions(id),
                steamid64 INTEGER NOT NULL REFERENCES players(steamid64),
                PRIMARY KEY (session_id, steamid64)
            );
            """;
        command.ExecuteNonQuery();
        EnsureSessionColumns(connection);
    }

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public IReadOnlyList<TeammateRecord> ReadPlayers()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT steamid64, nickname, first_seen, last_seen, match_count, last_map
            FROM players ORDER BY last_seen DESC, steamid64;
            """;
        using var reader = command.ExecuteReader();
        var players = new List<TeammateRecord>();
        while (reader.Read())
        {
            players.Add(new TeammateRecord(reader.GetInt64(0), reader.GetString(1),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                reader.GetInt32(4), reader.GetString(5)));
        }

        return players;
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
        {
            var host = reader.GetString(3);
            var server = string.IsNullOrWhiteSpace(host) ? reader.GetString(4) : host;
            list.Add(new TeammateEncounter(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                server,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6))));
        }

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
            var host = reader.GetString(4);
            var server = string.IsNullOrWhiteSpace(host) ? reader.GetString(5) : host;
            if (!map.TryGetValue(sid, out var list))
            {
                list = [];
                map[sid] = list;
            }

            list.Add(new TeammateEncounter(
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                server,
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7))));
        }

        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<TeammateEncounter>)pair.Value);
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

    private static void EnsureSessionColumns(SqliteConnection connection)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(sessions);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                existing.Add(reader.GetString(1));
        }

        if (!existing.Contains("mission"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE sessions ADD COLUMN mission TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }

        if (!existing.Contains("hostname"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE sessions ADD COLUMN hostname TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }
    }
}
