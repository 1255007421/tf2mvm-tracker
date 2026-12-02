using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public sealed class SessionTracker(StorageService storage)
{
    private static readonly TimeSpan OfflineGracePeriod = TimeSpan.FromMinutes(20);
    internal static readonly TimeSpan W666Threshold = TimeSpan.FromMinutes(20);
    internal static readonly TimeSpan UnknownWaveThreshold = TimeSpan.FromMinutes(5);
    private static readonly Regex WavePattern = new(
        @"(?:回合|波次|(?<![\p{L}\p{N}])wave)\s*[\[(（【]?\s*(?<current>\d+)\s*/\s*(?<total>\d+)(?:\s*[\])）】])?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WaitingForWavePattern = new(
        @"[\[(（【]\s*(?:等待中|waiting)\s*[.。…]*\s*[\])）】]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex W666Pattern = new(
        @"(?<![\p{L}\p{N}])(?:w666|(?:wave[\s_-]+)?666|caliginous)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GhostTownPattern = new(
        @"^mvm_ghost_town(?:_(?:a|b|rc|v)\d+[a-z]?)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private ActiveMatch? _active;
    private bool _mayResume = true;
    private string _pendingMission = "";
    private bool _hasAnnouncement;

    private sealed class ActiveMatch(string server, string map, DateTimeOffset startedAt, string mission, bool mayResume)
    {
        public string Server { get; set; } = server;
        public HashSet<string> ServerKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Map { get; } = map;
        public DateTimeOffset StartedAt { get; set; } = startedAt;
        public DateTimeOffset LastSeenAt { get; set; } = startedAt;
        public DateTimeOffset? LastPersistedAt { get; set; }
        public string Mission { get; set; } = mission;
        public string Hostname { get; set; } = "";
        public string HostnameKey { get; set; } = "";
        public bool MayResume { get; set; } = mayResume;
        public long? Id { get; set; }
        public int? Wave { get; set; }
        public int? WaveTotal { get; set; }
        public bool WaitingForWave { get; set; }
        public bool HasW666Marker { get; set; }
        public bool IsW666 => HasW666Marker || WaveTotal == 1 || (WaveTotal is null && GhostTownPattern.IsMatch(Map));
        public Dictionary<long, CurrentTeammate> Seen { get; } = [];
        public IReadOnlyList<CurrentTeammate> Roster { get; set; } = [];
        public string MissionDisplayValue => Mission.Length > 0 ? Mission : WaveTotal is { } total ? $"{total} 波任务" : "";
    }

    public CurrentMatch? Current
    {
        get
        {
            lock (_gate)
            {
                return _active is { } match
                    ? new CurrentMatch(match.Map, match.MissionDisplayValue, match.Wave, match.WaveTotal,
                        match.IsW666, match.StartedAt, match.Id, match.Roster, match.WaitingForWave)
                        { ServerKey = match.Server, ServerName = match.Hostname }
                    : null;
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
            OpenBoundary();
    }

    internal void ClearAll()
    {
        lock (_gate)
        {
            storage.ClearAll();
            OpenBoundary();
        }
    }

    public bool MarkBoundary(string? completedMission = null, string? startedMission = null,
        DateTimeOffset? observedAt = null, bool completed = false)
    {
        lock (_gate)
        {
            var changed = false;
            if (_active is { } match && (completed || !string.IsNullOrWhiteSpace(completedMission)))
            {
                if (!string.IsNullOrWhiteSpace(completedMission))
                    match.Mission = completedMission.Trim();
                if (observedAt is { } at && at > match.LastSeenAt)
                    match.LastSeenAt = at;
                if (match.Id.HasValue || match.Seen.Count > 0)
                    changed = Persist(match, qualifies: true, [], closing: true, forceMission: match.Mission.Length > 0);
            }
            else
                CloseActiveSession();

            OpenBoundary(startedMission);
            return changed;
        }
    }

    public bool MarkMissionAnnouncement()
    {
        lock (_gate)
        {
            var boundary = _hasAnnouncement;
            if (boundary)
            {
                CloseActiveSession();
                OpenBoundary();
            }
            _hasAnnouncement = true;
            return boundary;
        }
    }

    private void OpenBoundary(string? startedMission = null)
    {
        _active = null;
        _mayResume = false;
        _pendingMission = startedMission?.Trim() ?? "";
        _hasAnnouncement = false;
    }

    private void CloseActiveSession()
    {
        if (_active?.Id is not { } id)
            return;
        using var connection = storage.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET is_closed = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public bool Record(StatusSnapshot snapshot, long? ownSteamId, DateTimeOffset observedAt)
    {
        lock (_gate)
        {
            if (!snapshot.IsMvm)
            {
                CloseActiveSession();
                OpenBoundary();
                return false;
            }

            var hostname = snapshot.Hostname.Trim();
            var hostnameKey = HostnameKey(hostname);
            var address = snapshot.Address.Trim().ToUpperInvariant();
            var serverKeys = snapshot.ServerAliases.Append(address).Select(key => key.Trim().ToUpperInvariant())
                .Where(ServerIdentity.IsKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var server = serverKeys.Contains(address) ? address : serverKeys.FirstOrDefault() ?? hostnameKey;
            var map = snapshot.Map.ToLowerInvariant();
            var (wave, total) = ExtractWave(hostname);
            if (_active is { } previous && (previous.Map != map ||
                (previous.WaveTotal is { } oldTotal && total is { } newTotal && oldTotal != newTotal) ||
                !ServerIdentity.Matches(previous.ServerKeys, previous.HostnameKey, serverKeys, hostnameKey)))
            {
                CloseActiveSession();
                OpenBoundary();
            }

            var match = _active ??= new ActiveMatch(server, map, observedAt, _pendingMission, _mayResume);
            match.ServerKeys.UnionWith(serverKeys);
            _mayResume = false;
            _pendingMission = "";
            if (observedAt < match.StartedAt)
                match.StartedAt = observedAt;
            if (observedAt >= match.LastSeenAt)
            {
                match.LastSeenAt = observedAt;
                if (hostname.Length > 0)
                    match.Hostname = hostname;
                if (hostnameKey.Length > 0)
                    match.HostnameKey = hostnameKey;
                match.Wave = wave ?? match.Wave;
                match.WaveTotal = total ?? match.WaveTotal;
                match.WaitingForWave = total is null && WaitingForWavePattern.IsMatch(hostname);
            }
            match.HasW666Marker |= W666Pattern.IsMatch(match.Mission) ||
                W666Pattern.IsMatch(hostname) || W666Pattern.IsMatch(map) ||
                match.WaveTotal == 1;

            if (ownSteamId is null)
                return false;

            var roster = new List<CurrentTeammate>();
            foreach (var player in snapshot.Players.Where(player => player.SteamId64 != ownSteamId)
                         .DistinctBy(player => player.SteamId64))
            {
                if (!match.Seen.TryGetValue(player.SteamId64, out var seen))
                    seen = new(player.SteamId64, player.Nickname, observedAt, observedAt);
                else if (observedAt >= seen.LastSeen)
                    seen = seen with { Nickname = player.Nickname, LastSeen = observedAt };
                else if (observedAt < seen.FirstSeen)
                    seen = seen with { FirstSeen = observedAt };
                match.Seen[player.SteamId64] = seen;
                roster.Add(seen);
            }
            match.Roster = roster;

            var elapsed = observedAt - match.StartedAt;
            var qualifies = match.Seen.Count > 0 && (match.IsW666 ? elapsed >= W666Threshold :
                match.WaveTotal is { } count ? match.Wave is { } current && current * 2L > count :
                !match.WaitingForWave && elapsed >= UnknownWaveThreshold);
            return (match.Id.HasValue || match.MayResume || qualifies) && Persist(match, qualifies, roster);
        }
    }

    internal static int? ExtractWaveTotal(string hostname) => ExtractWave(hostname).Total;

    private static string HostnameKey(string hostname) =>
        WaitingForWavePattern.Replace(WavePattern.Replace(hostname, ""), "").TrimEnd(' ', '-', '_', '·', '|').ToUpperInvariant();

    internal static (int? Wave, int? Total) ExtractWave(string hostname)
    {
        var match = WavePattern.Match(hostname);
        return match.Success &&
            int.TryParse(match.Groups["current"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var wave) &&
            int.TryParse(match.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total) &&
            total > 0 && wave <= total
            ? (wave, total)
            : (null, null);
    }

    private bool Persist(ActiveMatch match, bool qualifies, IReadOnlyList<CurrentTeammate> roster,
        bool closing = false, bool forceMission = false)
    {
        using var connection = storage.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var id = match.Id;
        var startedAt = match.StartedAt;
        var mission = match.MissionDisplayValue;
        var server = match.Server;
        var resume = id is null && match.MayResume ? FindResume(transaction, match) : null;
        if (resume is { } session)
        {
            id = session.Id;
            server = session.Server;
            startedAt = session.StartedAt;
            if (match.Mission.Length == 0 && session.Mission.Length > 0)
                mission = session.Mission;
        }

        if (id is null && !qualifies)
            return false;

        var now = match.LastSeenAt.ToUnixTimeMilliseconds();
        if (id is null)
        {
            using var insert = Command(transaction, """
                INSERT INTO sessions (server_key, map, started_at, last_seen_at, mission, hostname, is_closed)
                VALUES ($server, $map, $start, $now, $mission, $hostname, $closed) RETURNING id;
                """, ("$server", server), ("$map", match.Map), ("$start", startedAt.ToUnixTimeMilliseconds()),
                ("$now", now), ("$mission", mission), ("$hostname", match.Hostname), ("$closed", closing));
            id = (long)insert.ExecuteScalar()!;
        }
        else
        {
            using var update = Command(transaction, """
                UPDATE sessions
                SET started_at = MIN(started_at, $start), last_seen_at = MAX(last_seen_at, $now),
                    mission = CASE WHEN $force OR mission = '' OR (mission = $fallback AND $explicit)
                                   THEN $mission ELSE mission END,
                    hostname = CASE WHEN $now >= last_seen_at AND $hostname <> '' THEN $hostname ELSE hostname END,
                    is_closed = MAX(is_closed, $closed)
                WHERE id = $id AND map = $map AND server_key = $server;
                """, ("$start", startedAt.ToUnixTimeMilliseconds()), ("$now", now), ("$force", forceMission),
                ("$explicit", match.Mission.Length > 0), ("$fallback", match.WaveTotal is { } total ? $"{total} 波任务" : ""),
                ("$mission", mission), ("$hostname", match.Hostname), ("$id", id.Value), ("$closed", closing),
                ("$server", server), ("$map", match.Map));
            if (update.ExecuteNonQuery() == 0)
            {
                // A previously deleted final member may have caused this session to be pruned.
                match.Id = null;
                transaction.Rollback();
                match.Seen.Clear();
                foreach (var player in roster)
                    match.Seen.Add(player.SteamId64, player);
                return roster.Count > 0 && Persist(match, qualifies: true, roster, closing, forceMission);
            }
        }

        foreach (var key in match.ServerKeys)
        {
            using var insert = Command(transaction, """
                INSERT INTO session_server_keys (session_id, server_key) VALUES ($id, $key)
                ON CONFLICT(session_id, server_key) DO NOTHING;
                """, ("$id", id.Value), ("$key", key));
            insert.ExecuteNonQuery();
        }

        var changed = match.Id is null || forceMission || match.LastSeenAt > match.LastPersistedAt;
        var players = match.Id is null ? match.Seen.Values.AsEnumerable() : roster;
        foreach (var player in players)
            changed |= RecordPlayer(transaction, id.Value, player, match.Map);

        transaction.Commit();
        match.Id = id;
        match.Server = server;
        if (resume is { } resumed)
            match.ServerKeys.UnionWith(resumed.ServerKeys);
        match.StartedAt = startedAt;
        match.LastPersistedAt = match.LastSeenAt;
        match.Mission = mission;
        match.HasW666Marker |= W666Pattern.IsMatch(mission);
        match.MayResume = false;
        return changed;
    }

    private static (long Id, DateTimeOffset StartedAt, string Mission, string Server, HashSet<string> ServerKeys)?
        FindResume(SqliteTransaction transaction, ActiveMatch match)
    {
        using var command = Command(transaction, """
            SELECT s.id, s.server_key, s.map, s.started_at, s.last_seen_at, s.hostname, s.mission, s.is_closed,
                COALESCE((SELECT group_concat(k.server_key, ' ') FROM session_server_keys k WHERE k.session_id = s.id), '')
            FROM sessions s WHERE EXISTS (SELECT 1 FROM session_players sp WHERE sp.session_id = s.id)
            ORDER BY s.id DESC LIMIT 1;
            """);
        using var reader = command.ExecuteReader();
        if (reader.Read() && !reader.GetBoolean(7) && reader.GetString(2) == match.Map)
        {
            var oldServer = reader.GetString(1);
            var oldHostname = reader.GetString(5);
            var oldHostnameKey = HostnameKey(oldHostname);
            var oldKeys = reader.GetString(8).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ServerIdentity.IsKey(oldServer))
                oldKeys.Add(oldServer);
            else if (oldHostnameKey.Length == 0)
                oldHostnameKey = HostnameKey(oldServer);

            var lastSeen = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
            var oldTotal = ExtractWaveTotal(oldHostname);
            var oldMission = reader.GetString(6);
            if ((match.StartedAt - lastSeen).Duration() <= OfflineGracePeriod &&
                (oldTotal is null || match.WaveTotal is null || oldTotal == match.WaveTotal) &&
                (match.Mission.Length == 0 || oldMission.Length == 0 || oldMission == match.Mission ||
                    (oldTotal is { } total && oldMission == $"{total} 波任务")) &&
                ServerIdentity.Matches(oldKeys, oldHostnameKey, match.ServerKeys, match.HostnameKey))
            {
                var start = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3));
                return (reader.GetInt64(0), start < match.StartedAt ? start : match.StartedAt, oldMission, oldServer, oldKeys);
            }
        }

        return null;
    }

    private static bool RecordPlayer(SqliteTransaction transaction, long sessionId, CurrentTeammate player, string map)
    {
        using var upsert = Command(transaction, """
            INSERT INTO players (steamid64, nickname, first_seen, last_seen, match_count, last_map)
            VALUES ($id, $name, $first, $last, 0, $map)
            ON CONFLICT(steamid64) DO UPDATE SET
                first_seen = MIN(players.first_seen, excluded.first_seen),
                last_seen = MAX(players.last_seen, excluded.last_seen),
                nickname = CASE WHEN excluded.last_seen >= players.last_seen THEN excluded.nickname ELSE players.nickname END,
                last_map = CASE WHEN excluded.last_seen >= players.last_seen THEN excluded.last_map ELSE players.last_map END
            WHERE excluded.first_seen < players.first_seen OR excluded.last_seen > players.last_seen
                OR (excluded.last_seen = players.last_seen AND
                    (excluded.nickname <> players.nickname OR excluded.last_map <> players.last_map));
            """, ("$id", player.SteamId64), ("$name", player.Nickname),
            ("$first", player.FirstSeen.ToUnixTimeMilliseconds()), ("$last", player.LastSeen.ToUnixTimeMilliseconds()), ("$map", map));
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
