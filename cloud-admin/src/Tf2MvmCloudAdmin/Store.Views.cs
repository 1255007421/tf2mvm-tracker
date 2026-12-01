using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store
{
    private const int PageSize = 40;
    private const int MaxPage = 100_000;

    private const string CandidateSource = """
        FROM players_pool p
        LEFT JOIN sightings s ON s.id = CASE WHEN $mine = 1 THEN (
            SELECT own.id FROM sightings own WHERE own.steam_id = p.steam_id AND own.account_id = $actor
            ORDER BY own.seen_at DESC, own.id DESC LIMIT 1
        ) ELSE p.latest_sighting_id END
        LEFT JOIN accounts a ON a.id = s.account_id
        LEFT JOIN aggregates g ON g.steam_id = p.steam_id
        """;

    private static readonly string CandidateFields = $"""
        SELECT p.steam_id, {PlayerNickname}, COALESCE(s.map, ''), COALESCE(s.mission, ''),
            COALESCE(s.server_name, ''), s.seen_at, COALESCE(a.display_name, ''),
            g.tier, g.reason, g.positive_weight, g.negative_weight, g.vote_count,
            g.distinct_negative_matches, g.concentrated
        """;

    private sealed record Candidate(string SteamId64, string Nickname, string Map, string Mission, string ServerName,
        DateTime? SeenAt, string Reporter, Tier? Tier, string Reason, double PositiveWeight, double NegativeWeight,
        int VoteCount, int DistinctNegativeMatches, bool ConcentratedSingleMatch)
    {
        public double NetScore => PositiveWeight - NegativeWeight;
    }

    public object Candidates(string? session, bool mine, string? search, string? map, string? mission, int page) =>
        Authenticated(session, Voters, (db, actor, now) =>
        {
            ProcessExpiredVotes(db, now);
            var match = $"""
                WHERE ($mine = 0 OR s.id IS NOT NULL)
                    AND ($search = '' OR instr(lower({PlayerNickname}), lower($search)) > 0)
                    AND ($map = '' OR instr(lower(s.map), lower($map)) > 0)
                    AND ($mission = '' OR instr(lower(s.mission), lower($mission)) > 0)
                """;
            return Page(db, page, CandidateFields, CandidateSource + " " + match,
                "COALESCE(s.seen_at, p.updated_at) DESC, s.id DESC, p.steam_id", ReadCandidate,
                ("$actor", actor.Id), ("$mine", mine), ("$search", Input.Text(search, 128)),
                ("$map", Input.Text(map, 128)), ("$mission", Input.Text(mission, 160)));
        });

    public object Overview(string? session, string? tier, string? search, bool concentrated, int page) =>
        Authenticated(session, null, (db, actor, now) =>
        {
            ProcessExpiredVotes(db, now);
            if (!string.IsNullOrEmpty(tier) && !Enum.GetNames<Tier>().Contains(tier))
                throw new ApiFailure(400, "分级筛选无效。");

            var match = $"""
                WHERE g.steam_id IS NOT NULL AND ($tier = '' OR g.tier = $tier)
                    AND ($concentrated = 0 OR g.concentrated = 1)
                    AND ($search = '' OR instr(lower({PlayerNickname}), lower($search)) > 0
                        OR instr(lower(s.map), lower($search)) > 0 OR instr(lower(g.reason), lower($search)) > 0)
                """;
            var summarized = db.All("SELECT tier, COUNT(*), SUM(concentrated) FROM aggregates GROUP BY tier",
                reader => (Tier: reader.GetString(0), Total: reader.GetInt32(1), Flagged: reader.GetInt32(2)));
            var counts = Counts([]);
            foreach (var group in summarized)
                counts[group.Tier] = group.Total;

            var state = State(db);
            return new
            {
                state.Version, state.UpdatedAt, Counts = counts, ConcentratedCount = summarized.Sum(group => group.Flagged),
                Players = Page(db, page, CandidateFields, CandidateSource + " " + match, """
                    CASE g.tier WHEN 'Red' THEN 1 WHEN 'Orange' THEN 2 WHEN 'Yellow' THEN 3
                        WHEN 'Reliable' THEN 4 ELSE 5 END, g.updated_at DESC, p.steam_id
                    """, ReadCandidate, ("$actor", actor.Id), ("$mine", false), ("$tier", tier ?? ""),
                    ("$concentrated", concentrated), ("$search", Input.Text(search, 160)))
            };
        });

    public object PlayerDetail(string? session, long steamId, int sightingPage, int votePage) => Authenticated(session, null, (db, actor, now) =>
    {
        ProcessExpiredVotes(db, now);
        var player = db.One(CandidateFields + " " + CandidateSource + " WHERE p.steam_id = $steam", ReadCandidate,
            ("$mine", false), ("$actor", actor.Id), ("$steam", steamId))
            ?? throw new ApiFailure(404, "找不到该候选玩家。");
        var pinnedReason = db.One("SELECT pinned_reason FROM players_pool WHERE steam_id = $steam",
            reader => reader.GetString(0), ("$steam", steamId));
        const string choiceFields = """
            SELECT v.account_id, a.display_name, a.roles, v.direction, v.reason, v.updated_at, v.expires_at,
                v.revoked, a.is_disabled, v.sighting_id, v.expired_processed, v.map, v.mission
            """;
        const string ballots = "FROM votes v JOIN accounts a ON a.id = v.account_id WHERE v.steam_id = $steam";
        var settings = GetWeights(db);
        var votes = Page(db, votePage, choiceFields, ballots, "v.updated_at DESC, v.account_id",
            reader => ReadVote(reader, settings, now), ("$steam", steamId));
        var own = db.One(choiceFields + " " + ballots + " AND v.account_id = $actor",
            reader => ReadVote(reader, settings, now), ("$steam", steamId), ("$actor", actor.Id));
        var sightings = Page(db, sightingPage, """
            SELECT s.id, s.nickname, s.map, s.mission, s.server_name, s.seen_at, a.display_name, s.reporter_steam_id, s.local_tier
            """, "FROM sightings s JOIN accounts a ON a.id = s.account_id WHERE s.steam_id = $steam",
            "s.seen_at DESC, s.id DESC", reader => new
            {
                Id = reader.GetInt64(0), Nickname = reader.GetString(1), Map = reader.GetString(2),
                Mission = reader.GetString(3), ServerName = reader.GetString(4), SeenAt = Utc(reader.GetInt64(5)),
                Reporter = reader.GetString(6), ReporterSteamId64 = Input.SteamId(reader.GetInt64(7)),
                LocalTier = reader.IsDBNull(8) ? null : reader.GetString(8)
            }, ("$steam", steamId));
        return new { Player = player, PinnedReason = pinnedReason, OwnVote = own, Votes = votes, Sightings = sightings };
    });

    public object AuditLog(string? session, int page) => Authenticated(session, Managers, (db, _, _) =>
        Page(db, page, "SELECT l.occurred_at, a.display_name, l.action, l.target, l.detail",
            "FROM audit l LEFT JOIN accounts a ON a.id = l.actor_id", "l.id DESC", reader => new
            {
                OccurredAt = Utc(reader.GetInt64(0)), Actor = reader.IsDBNull(1) ? "系统" : reader.GetString(1),
                Action = reader.GetString(2), Target = reader.GetString(3), Detail = reader.GetString(4)
            }), write: false);

    private static Candidate ReadCandidate(SqliteDataReader reader)
    {
        var unrated = reader.IsDBNull(7);
        return new Candidate(Input.SteamId(reader.GetInt64(0)), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : Utc(reader.GetInt64(5)), reader.GetString(6),
            unrated ? null : Enum.Parse<Tier>(reader.GetString(7)), unrated ? "" : reader.GetString(8),
            unrated ? 0 : reader.GetDouble(9), unrated ? 0 : reader.GetDouble(10), unrated ? 0 : reader.GetInt32(11),
            unrated ? 0 : reader.GetInt32(12), !unrated && reader.GetBoolean(13));
    }

    private static object ReadVote(SqliteDataReader reader, Weights weights, long now)
    {
        var roles = (Role)reader.GetInt32(2);
        var expires = reader.IsDBNull(6) ? (long?)null : reader.GetInt64(6);
        var status = reader.GetBoolean(7) ? "Revoked" : reader.GetBoolean(10) || expires <= now ? "Expired" :
            reader.GetBoolean(8) ? "Disabled" : (roles & Voters) == 0 ? "Inactive" : "Active";
        var updatedAt = reader.GetInt64(5);
        return new
        {
            AccountId = reader.GetInt64(0), Voter = reader.GetString(1), Roles = Roles.List(roles),
            Direction = Enum.Parse<Direction>(reader.GetString(3)), Reason = reader.GetString(4),
            UpdatedAt = Utc(updatedAt), ExpiresAt = expires.HasValue ? Utc(expires.Value) : (DateTime?)null,
            ExpiresInDays = expires.HasValue ? (int?)TimeSpan.FromMilliseconds(expires.Value - updatedAt).TotalDays : null,
            Status = status, Weight = weights.Maximum(roles), SightingId = reader.IsDBNull(9) ? (long?)null : reader.GetInt64(9),
            Map = reader.GetString(11), Mission = reader.GetString(12)
        };
    }

    private static object Page<T>(Queries db, int requested, string fields, string from, string order,
        Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        var total = db.One("SELECT COUNT(*) " + from, reader => reader.GetInt64(0), args);
        var last = (int)Math.Min(MaxPage, Math.Max(1, (total + PageSize - 1) / PageSize));
        var page = Math.Clamp(requested, 1, last);
        var rows = db.All(fields + " " + from + " ORDER BY " + order + " LIMIT $limit OFFSET $offset", map,
            [.. args, ("$limit", PageSize), ("$offset", (page - 1) * PageSize)]);
        return new { Items = rows, Page = page, PageSize, Total = total };
    }
}
