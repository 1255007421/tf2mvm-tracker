using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class SessionTracker(StorageService storage)
{
    private static readonly TimeSpan GracePeriod = TimeSpan.FromMinutes(20);
    private readonly object _gate = new();
    private bool _observedOtherMap;

    public bool Record(StatusSnapshot snapshot, long? ownSteamId, DateTimeOffset observedAt)
    {
        lock (_gate)
        {
            if (!snapshot.IsMvm)
            {
                _observedOtherMap = true;
                return false;
            }

            if (ownSteamId is null)
                return false;

            // Length-prefix the hostname so its punctuation cannot collide with the address.
            var hostname = snapshot.Hostname.Trim().ToUpperInvariant();
            var server = FormattableString.Invariant($"{hostname.Length}:{hostname}{snapshot.Address.Trim().ToUpperInvariant()}");
            var map = snapshot.Map.ToLowerInvariant();
            var now = observedAt.ToUnixTimeMilliseconds();

            using var connection = storage.Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var sessionId = FindOrCreateSession(transaction, server, map, now);
            var changed = false;
            foreach (var player in snapshot.Players.Where(player => player.SteamId64 != ownSteamId))
            {
                changed |= RecordPlayer(transaction, sessionId, player, map, now);
            }

            transaction.Commit();
            _observedOtherMap = false;
            return changed;
        }
    }

    private long FindOrCreateSession(SqliteTransaction transaction, string server, string map, long now)
    {
        using var latest = Command(transaction, """
            SELECT id, server_key, map, last_seen_at FROM sessions ORDER BY id DESC LIMIT 1;
            """);
        using (var reader = latest.ExecuteReader())
        {
            if (reader.Read() && !_observedOtherMap && reader.GetString(1) == server &&
                reader.GetString(2) == map && Math.Abs(now - reader.GetInt64(3)) <= GracePeriod.TotalMilliseconds)
            {
                var id = reader.GetInt64(0);
                reader.Close();
                using var update = Command(transaction, """
                    UPDATE sessions
                    SET started_at = MIN(started_at, $now), last_seen_at = MAX(last_seen_at, $now)
                    WHERE id = $id AND ($now < started_at OR $now > last_seen_at);
                    """, ("$now", now), ("$id", id));
                update.ExecuteNonQuery();
                return id;
            }
        }

        using var insert = Command(transaction, """
            INSERT INTO sessions (server_key, map, started_at, last_seen_at)
            VALUES ($server, $map, $now, $now) RETURNING id;
            """, ("$server", server), ("$map", map), ("$now", now));
        return (long)insert.ExecuteScalar()!;
    }

    private static bool RecordPlayer(SqliteTransaction transaction, long sessionId, StatusPlayer player, string map, long now)
    {
        using var upsert = Command(transaction, """
            INSERT INTO players (steamid64, nickname, first_seen, last_seen, match_count, last_map)
            VALUES ($id, $name, $now, $now, 0, $map)
            ON CONFLICT(steamid64) DO UPDATE SET
                first_seen = MIN(players.first_seen, excluded.first_seen),
                last_seen = MAX(players.last_seen, excluded.last_seen),
                nickname = CASE WHEN excluded.last_seen >= players.last_seen THEN excluded.nickname ELSE players.nickname END,
                last_map = CASE WHEN excluded.last_seen >= players.last_seen THEN excluded.last_map ELSE players.last_map END
            WHERE excluded.first_seen < players.first_seen OR excluded.last_seen > players.last_seen
                OR (excluded.last_seen = players.last_seen AND
                    (excluded.nickname <> players.nickname OR excluded.last_map <> players.last_map));
            """, ("$id", player.SteamId64), ("$name", player.Nickname), ("$now", now), ("$map", map));
        var updated = upsert.ExecuteNonQuery() != 0;

        using var link = Command(transaction, """
            INSERT INTO session_players (session_id, steamid64) VALUES ($session, $id)
            ON CONFLICT(session_id, steamid64) DO NOTHING;
            """, ("$session", sessionId), ("$id", player.SteamId64));
        if (link.ExecuteNonQuery() == 0)
            return updated;

        using var increase = Command(transaction,
            "UPDATE players SET match_count = match_count + 1 WHERE steamid64 = $id;", ("$id", player.SteamId64));
        increase.ExecuteNonQuery();
        return true;
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
}
