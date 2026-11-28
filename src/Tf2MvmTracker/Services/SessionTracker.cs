using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class SessionTracker(StorageService storage)
{
    private static readonly TimeSpan OfflineGracePeriod = TimeSpan.FromMinutes(20);
    private static readonly Regex WaveTotalPattern = new(
        @"(?:回合|波次|wave)\s*[\[(]?\s*\d+\s*/\s*(?<total>\d+)\s*[\])]?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private long? _activeSessionId;
    private string _activeServer = "";
    private string _activeMap = "";
    private int? _activeWaveTotal;
    private string _pendingMission = "";
    private bool _sessionHasMissionAnnouncement;
    private bool _boundarySignaled;

    /// <summary>Resets all in-memory tracking state (e.g. after clearing the database).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _activeSessionId = null;
            _activeServer = "";
            _activeMap = "";
            _activeWaveTotal = null;
            _pendingMission = "";
            _sessionHasMissionAnnouncement = false;
            _boundarySignaled = false;
        }
    }

    /// <summary>
    /// Marks an explicit map/mission/connection boundary (disconnect, map reload, mission change/completion,
    /// or TF2 process restart) so the next MvM snapshot always starts a fresh map-count session.
    /// </summary>
    public void MarkBoundary(string? completedMission = null, string? startedMission = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(completedMission) && _activeSessionId is { } finishedId)
                UpdateSessionMission(finishedId, completedMission.Trim());

            if (_activeSessionId is not null)
                _boundarySignaled = true;
            _activeSessionId = null;
            _activeServer = "";
            _activeMap = "";
            _activeWaveTotal = null;
            _pendingMission = string.IsNullOrWhiteSpace(startedMission) ? "" : startedMission.Trim();
            _sessionHasMissionAnnouncement = false;
        }
    }

    /// <summary>
    /// Tracks mission announcements (e.g. community [MR] mission rating lines). The first announcement after
    /// joining a map tags the current session; a subsequent announcement on the same map signals a new mission
    /// and returns true so the caller can trigger a fresh status snapshot.
    /// </summary>
    public bool MarkMissionAnnouncement()
    {
        lock (_gate)
        {
            if (!_sessionHasMissionAnnouncement)
            {
                _sessionHasMissionAnnouncement = true;
                return false;
            }

            if (_activeSessionId is not null)
                _boundarySignaled = true;
            _activeSessionId = null;
            _activeServer = "";
            _activeMap = "";
            _activeWaveTotal = null;
            _pendingMission = "";
            _sessionHasMissionAnnouncement = true;
            return true;
        }
    }

    public bool Record(StatusSnapshot snapshot, long? ownSteamId, DateTimeOffset observedAt)
    {
        lock (_gate)
        {
            if (!snapshot.IsMvm)
            {
                MarkBoundary();
                _boundarySignaled = true;
                return false;
            }

            if (ownSteamId is null)
                return false;

            // Prefer the stable server address/SteamID over dynamic hostnames (which often mutate per wave).
            var address = snapshot.Address.Trim().ToUpperInvariant();
            var hostname = snapshot.Hostname.Trim();
            var server = address.Length > 0 ? address : hostname.ToUpperInvariant();
            var map = snapshot.Map.ToLowerInvariant();
            var waveTotal = ExtractWaveTotal(hostname);
            var fallbackMission = waveTotal is { } total ? $"{total} 波任务" : "";
            var now = observedAt.ToUnixTimeMilliseconds();

            using var connection = storage.Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var sessionId = FindOrCreateSession(transaction, server, map, hostname, waveTotal, fallbackMission, now);
            var changed = false;
            foreach (var player in snapshot.Players.Where(player => player.SteamId64 != ownSteamId))
            {
                changed |= RecordPlayer(transaction, sessionId, player, map, now);
            }

            transaction.Commit();
            _activeSessionId = sessionId;
            _activeServer = server;
            _activeMap = map;
            if (waveTotal is not null)
                _activeWaveTotal = waveTotal;
            _pendingMission = "";
            _boundarySignaled = false;
            return changed;
        }
    }

    internal static int? ExtractWaveTotal(string hostname)
    {
        var match = WaveTotalPattern.Match(hostname);
        return match.Success && int.TryParse(match.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total) && total > 0
            ? total
            : null;
    }

    private void UpdateSessionMission(long sessionId, string mission)
    {
        using var connection = storage.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET mission = $mission WHERE id = $id;";
        command.Parameters.AddWithValue("$mission", mission);
        command.Parameters.AddWithValue("$id", sessionId);
        command.ExecuteNonQuery();
    }

    private long FindOrCreateSession(SqliteTransaction transaction, string server, string map, string hostname,
        int? waveTotal, string fallbackMission, long now)
    {
        // Case 1: Continuous in-game session on the same server, map, and mission.
        // Regardless of elapsed time (even >1 hour without joins/leaves), keep the same map session.
        if (_activeSessionId is { } activeId && !_boundarySignaled &&
            _activeServer == server && _activeMap == map &&
            (_activeWaveTotal is null || waveTotal is null || _activeWaveTotal == waveTotal))
        {
            UpdateSessionBounds(transaction, activeId, hostname, fallbackMission, now);
            return activeId;
        }

        // Case 2: First record after app launch/restart (no active session yet and no explicit boundary).
        // Resume the latest SQLite session only if it matches server+map within the 20-minute offline grace window.
        if (_activeSessionId is null && !_boundarySignaled)
        {
            using var latest = Command(transaction, """
                SELECT id, server_key, map, last_seen_at FROM sessions ORDER BY id DESC LIMIT 1;
                """);
            using var reader = latest.ExecuteReader();
            if (reader.Read() && reader.GetString(1) == server &&
                reader.GetString(2) == map && Math.Abs(now - reader.GetInt64(3)) <= OfflineGracePeriod.TotalMilliseconds)
            {
                var id = reader.GetInt64(0);
                reader.Close();
                UpdateSessionBounds(transaction, id, hostname, fallbackMission, now);
                return id;
            }
        }

        // Case 3: New map, new server, mission change, explicit boundary, or >20 min offline gap.
        if (_activeServer != server || _activeMap != map)
            _sessionHasMissionAnnouncement = false;
        _activeWaveTotal = waveTotal;
        var initialMission = _pendingMission.Length > 0 ? _pendingMission : fallbackMission;
        using var insert = Command(transaction, """
            INSERT INTO sessions (server_key, map, started_at, last_seen_at, mission, hostname)
            VALUES ($server, $map, $now, $now, $mission, $hostname) RETURNING id;
            """, ("$server", server), ("$map", map), ("$now", now), ("$mission", initialMission), ("$hostname", hostname));
        return (long)insert.ExecuteScalar()!;
    }

    private static void UpdateSessionBounds(SqliteTransaction transaction, long id, string hostname, string fallbackMission, long now)
    {
        using var update = Command(transaction, """
            UPDATE sessions
            SET started_at = MIN(started_at, $now),
                last_seen_at = MAX(last_seen_at, $now),
                mission = CASE WHEN mission = '' AND $mission <> '' THEN $mission ELSE mission END,
                hostname = CASE WHEN $hostname <> '' THEN $hostname ELSE hostname END
            WHERE id = $id;
            """, ("$now", now), ("$mission", fallbackMission), ("$hostname", hostname), ("$id", id));
        update.ExecuteNonQuery();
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
