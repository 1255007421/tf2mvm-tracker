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
                started_at INTEGER NOT NULL, last_seen_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS session_players (
                session_id INTEGER NOT NULL REFERENCES sessions(id),
                steamid64 INTEGER NOT NULL REFERENCES players(steamid64),
                PRIMARY KEY (session_id, steamid64)
            );
            """;
        command.ExecuteNonQuery();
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
}
