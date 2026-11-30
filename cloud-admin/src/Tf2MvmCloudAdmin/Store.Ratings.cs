using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store
{
    private const int SightingLimit = 200;
    private sealed record SightingRow(long Id, string? LocalTier, string LocalReason);
    private sealed record AutoVote(long SteamId, long SightingId, long SeenAt, Direction Direction, string Reason);
    private sealed record PlayerVotes(long SteamId, string Nickname, string PinnedReason, List<ActiveVote> Ballots);
    private sealed record RatedPlayer(long SteamId, string Nickname, Score Score);

    public object UploadSightings(string? token, SightingRequest request) => database.Run(db =>
    {
        var actor = TokenActor(db, token) ?? throw new ApiFailure(401, "客户端令牌无效。");
        if (!Input.IsSteamId(request.ReporterSteamId64) || request.Entries is null)
            throw new ApiFailure(400, "缺少有效的上报者 SteamID64 或对局记录。");
        var now = Now;
        var accepted = 0;
        var affected = new HashSet<long>();
        var automatic = new Dictionary<long, AutoVote>();
        foreach (var entry in request.Entries.Take(SightingLimit))
        {
            var map = Input.Text(entry?.Map, 128);
            if (entry is null || entry.SeenAt is not { } seen || !Input.IsSteamId(entry.SteamId64) ||
                entry.SteamId64 == request.ReporterSteamId64 || !map.StartsWith("mvm_", StringComparison.OrdinalIgnoreCase))
                continue;

            RecordSighting(db, actor, request.ReporterSteamId64, entry, map, seen.ToUnixTimeMilliseconds(), affected, automatic);
            accepted++;
        }

        foreach (var vote in automatic.Values)
        {
            var previousContext = db.One("""
                SELECT s.seen_at FROM votes v JOIN sightings s ON s.id = v.sighting_id
                WHERE v.account_id = $account AND v.steam_id = $steam
                """, reader => (long?)reader.GetInt64(0), ("$account", actor.Id), ("$steam", vote.SteamId));
            if (previousContext > vote.SeenAt)
                continue;
            SaveVote(db, actor.Id, vote.SteamId, vote.Direction, vote.Reason, now, null, vote.SightingId);
            affected.Add(vote.SteamId);
            Audit(db, now, actor.Id, "上报自动评价", Input.SteamId(vote.SteamId), vote.Direction.ToString());
        }

        var expired = ProcessExpiredVotes(db, now, publish: false);
        if (affected.Count > 0 || expired)
        {
            Recalculate(db, affected, now);
            Publish(db, now);
        }
        return new { Accepted = accepted, Skipped = request.Entries.Count - accepted, Message = $"已接收 {accepted} 条真实对局记录" };
    });

    private static void RecordSighting(Queries db, Actor actor, long reporter, SightingInput entry,
        string map, long seen, HashSet<long> affected, Dictionary<long, AutoVote> automatic)
    {
        var steamId = entry.SteamId64;
        var nickname = Input.Text(entry.Nickname, 128);
        var mission = Input.Text(entry.Mission, 160);
        var server = Input.Text(entry.ServerName, 160);
        var reason = Input.Text(entry.Reason, 1000);
        var direction = entry.LocalTier switch
        {
            "Red" or "Orange" or "Yellow" => Direction.Negative,
            "Green" => Direction.Positive,
            _ => (Direction?)null
        };
        var tier = direction.HasValue ? entry.LocalTier : null;
        var identity = new (string, object?)[]
        {
            ("$account", actor.Id), ("$reporter", reporter), ("$steam", steamId), ("$map", map),
            ("$mission", mission), ("$server", server), ("$seen", seen)
        };
        var old = db.One("""
            SELECT id, local_tier, local_reason FROM sightings
            WHERE account_id = $account AND reporter_steam_id = $reporter AND steam_id = $steam
                AND map = $map AND mission = $mission AND server_name = $server AND seen_at = $seen
            """, reader => new SightingRow(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2)), identity);
        var publishedNickname = db.One("""
            SELECT s.nickname FROM aggregates g JOIN players_pool p ON p.steam_id = g.steam_id
            JOIN sightings s ON s.id = p.latest_sighting_id WHERE p.steam_id = $steam
            """, reader => reader.GetString(0), ("$steam", steamId));

        long sightingId;
        if (old is null)
        {
            sightingId = db.One("""
                INSERT INTO sightings (account_id, reporter_steam_id, steam_id, nickname, map, mission,
                    server_name, seen_at, local_tier, local_reason)
                VALUES ($account, $reporter, $steam, $nick, $map, $mission, $server, $seen, $tier, $reason)
                RETURNING id
                """, reader => reader.GetInt64(0), [.. identity, ("$nick", nickname), ("$tier", tier), ("$reason", reason)]);
        }
        else
        {
            sightingId = old.Id;
            db.Execute("""
                UPDATE sightings SET nickname = $nick, local_tier = COALESCE($tier, local_tier),
                    local_reason = CASE WHEN $tier IS NULL THEN local_reason ELSE $reason END WHERE id = $id
                """, ("$nick", nickname), ("$tier", tier), ("$reason", reason), ("$id", sightingId));
        }
        db.Execute("""
            INSERT INTO players_pool (steam_id, latest_sighting_id) VALUES ($steam, $sighting)
            ON CONFLICT(steam_id) DO UPDATE SET latest_sighting_id = excluded.latest_sighting_id
            WHERE ($seen, $sighting) > (
                SELECT seen_at, id FROM sightings WHERE id = players_pool.latest_sighting_id
            )
            """, ("$steam", steamId), ("$sighting", sightingId), ("$seen", seen));

        if (publishedNickname is not null && publishedNickname != db.One("""
            SELECT s.nickname FROM players_pool p JOIN sightings s ON s.id = p.latest_sighting_id WHERE p.steam_id = $steam
            """, reader => reader.GetString(0), ("$steam", steamId)))
            affected.Add(steamId);

        if (direction is { } resolved && (old is null || old.LocalTier != tier || old.LocalReason != reason))
        {
            if (!automatic.TryGetValue(steamId, out var current) || (seen, sightingId).CompareTo((current.SeenAt, current.SightingId)) >= 0)
                automatic[steamId] = new AutoVote(steamId, sightingId, seen, resolved, reason);
        }
    }

    public object Vote(string? session, VoteRequest request) => Authenticated(session, Everyone, (db, actor, now) =>
    {
        var steamId = request.SteamId64;
        RequireSightedPlayer(db, steamId);
        if (request.Direction is not { } direction)
            throw new ApiFailure(400, "请选择正面或负面评价。");

        var days = request.ExpiresInDays;
        if (days is not (null or 0) &&
            (direction != Direction.Negative || days is not (30 or 90 or 180)))
            throw new ApiFailure(400, "负面评价观察期可选永久、30、90 或 180 天。");

        var sightingId = db.One("""
            SELECT id FROM sightings WHERE steam_id = $steam AND account_id = $actor
            ORDER BY seen_at DESC, id DESC LIMIT 1
            """, reader => (long?)reader.GetInt64(0), ("$steam", steamId), ("$actor", actor.Id));
        long? expires = days is > 0 ? now + (long)TimeSpan.FromDays(days.Value).TotalMilliseconds : null;
        SaveVote(db, actor.Id, steamId, direction, Input.Text(request.Reason, 1000), now, expires, sightingId);
        ProcessExpiredVotes(db, now, publish: false);
        Recalculate(db, [steamId], now);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "提交评价", Input.SteamId(steamId), $"{direction} · v{version}");
        return new { Version = version };
    });

    public object RevokeVote(string? session, long steamId) => Authenticated(session, Everyone, (db, actor, now) =>
    {
        RequireSightedPlayer(db, steamId);
        var changed = db.Execute("""
            UPDATE votes SET revoked = 1, updated_at = $now
            WHERE steam_id = $steam AND account_id = $account AND revoked = 0
            """, ("$now", now), ("$steam", steamId), ("$account", actor.Id));
        if (changed == 0)
            return new { Version = State(db).Version };
        ProcessExpiredVotes(db, now, publish: false);
        Recalculate(db, [steamId], now);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "撤销评价", Input.SteamId(steamId), $"v{version}");
        return new { Version = version };
    });

    public object PinReason(string? session, long steamId, ReasonRequest request) =>
        Authenticated(session, Managers, (db, actor, now) =>
        {
            RequireSightedPlayer(db, steamId);
            var reason = Input.Text(request.Reason, 180);
            var changed = db.Execute("""
                UPDATE players_pool SET pinned_reason = $reason WHERE steam_id = $steam AND pinned_reason <> $reason
                """, ("$reason", reason), ("$steam", steamId));
            if (changed == 0)
                return new { Version = State(db).Version };

            ProcessExpiredVotes(db, now, publish: false);
            Recalculate(db, [steamId], now);
            var version = Publish(db, now);
            Audit(db, now, actor.Id, reason.Length == 0 ? "清除置顶原因" : "设置置顶原因",
                Input.SteamId(steamId), $"v{version}");
            return new { Version = version };
        });

    private static void RequireSightedPlayer(Queries db, long steamId)
    {
        if (!Input.IsSteamId(steamId) || db.One("SELECT id FROM sightings WHERE steam_id = $steam LIMIT 1",
                reader => reader.GetInt64(0), ("$steam", steamId)) == 0)
            throw new ApiFailure(400, "只能为真实对局候选池中已有的玩家评价。");
    }

    private static void SaveVote(Queries db, long account, long steamId, Direction direction, string reason,
        long now, long? expires, long? sightingId) => db.Execute("""
            INSERT INTO votes (account_id, steam_id, direction, reason, updated_at, expires_at, sighting_id)
            VALUES ($account, $steam, $direction, $reason, $now, $expires, $sighting)
            ON CONFLICT(account_id, steam_id) DO UPDATE SET direction = excluded.direction, reason = excluded.reason,
                updated_at = excluded.updated_at, expires_at = excluded.expires_at, sighting_id = excluded.sighting_id,
                revoked = 0, expired_processed = 0
            """, ("$account", account), ("$steam", steamId), ("$direction", direction.ToString()),
            ("$reason", reason), ("$now", now), ("$expires", expires), ("$sighting", sightingId));

    public object Meta(string? token) => database.Run(db =>
    {
        RequireSyncToken(db, token);
        ProcessExpiredVotes(db, Now);
        var state = State(db);
        var count = db.One("SELECT COUNT(*) FROM aggregates", reader => reader.GetInt32(0));
        return new { state.Version, state.UpdatedAt, Count = count };
    });

    public TierSnapshot Snapshot(string? token) => database.Run(db =>
    {
        RequireSyncToken(db, token);
        ProcessExpiredVotes(db, Now);
        var state = State(db);
        var items = db.All("""
            SELECT g.steam_id, s.nickname, g.tier, g.reason, g.positive_weight, g.negative_weight, g.vote_count, g.updated_at
            FROM aggregates g JOIN players_pool p ON g.steam_id = p.steam_id
            JOIN sightings s ON s.id = p.latest_sighting_id ORDER BY g.steam_id
            """, reader =>
        {
            var positive = reader.GetDouble(4);
            var negative = reader.GetDouble(5);
            return new TierItem(reader.GetInt64(0), reader.GetString(1), Enum.Parse<Tier>(reader.GetString(2)),
                reader.GetString(3), positive, negative, positive - negative, reader.GetInt32(6), Utc(reader.GetInt64(7)));
        });
        return new TierSnapshot(state.Version, state.UpdatedAt, items);
    });

    public object WeightSettings(string? session) => Authenticated(session, Role.Creator, (db, _, _) =>
    {
        var state = State(db);
        return new { Weights = GetWeights(db), state.RequireTokenForSync, state.Version };
    }, write: false);

    public object PreviewWeights(string? session, WeightsRequest request) => Authenticated(session, Role.Creator, (db, _, now) =>
    {
        var current = GetWeights(db);
        var proposed = request.Apply(current);
        var voters = ReadPlayerVotes(db, now);
        var before = Grade(voters, current).ToDictionary(player => player.SteamId);
        var after = Grade(voters, proposed);
        var changes = after.Where(player => player.Score.Tier != before[player.SteamId].Score.Tier).ToArray();
        return new
        {
            ChangedCount = changes.Length,
            BeforeCounts = Counts(before.Values.Select(player => player.Score.Tier)),
            AfterCounts = Counts(after.Select(player => player.Score.Tier)),
            Changes = changes.Take(30).Select(player =>
            {
                var old = before[player.SteamId].Score;
                return new
                {
                    SteamId64 = Input.SteamId(player.SteamId), player.Nickname, BeforeTier = old.Tier,
                    AfterTier = player.Score.Tier, BeforeNetScore = old.NetScore, AfterNetScore = player.Score.NetScore,
                    NetScoreChange = player.Score.NetScore - old.NetScore
                };
            })
        };
    }, write: false);

    public object SaveWeights(string? session, WeightsRequest request) => Authenticated(session, Role.Creator, (db, actor, now) =>
    {
        var settings = request.Apply(GetWeights(db));
        db.Execute("""
            UPDATE settings SET creator_weight = $creator, owner_weight = $owner,
                admin_weight = $admin, evaluator_weight = $evaluator, red_threshold = $red,
                orange_threshold = $orange, yellow_threshold = $yellow, reliable_threshold = $reliable WHERE id = 1
            """, ("$creator", settings.CreatorWeight), ("$owner", settings.OwnerWeight),
            ("$admin", settings.AdminWeight), ("$evaluator", settings.EvaluatorWeight), ("$red", settings.RedThreshold),
            ("$orange", settings.OrangeThreshold), ("$yellow", settings.YellowThreshold), ("$reliable", settings.ReliableThreshold));

        MarkExpiredVotes(db, now);
        db.Execute("DELETE FROM aggregates");
        foreach (var player in Grade(ReadPlayerVotes(db, now), settings))
            WriteScore(db, player.SteamId, player.Score, now);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "保存权重并发布", "weights",
            FormattableString.Invariant($"v{version} · {settings.CreatorWeight}/{settings.OwnerWeight}/{settings.AdminWeight}/{settings.EvaluatorWeight} · 阈值 {settings.RedThreshold}/{settings.OrangeThreshold}/{settings.YellowThreshold}/{settings.ReliableThreshold}"));
        return new { Version = version };
    });

    public object SetSettings(string? session, SettingsRequest request) => Authenticated(session, Role.Creator, (db, actor, now) =>
    {
        var required = request.RequireTokenForSync ?? throw new ApiFailure(400, "请指定是否要求客户端令牌。");
        db.Execute("UPDATE settings SET require_token = $value WHERE id = 1", ("$value", required));
        Audit(db, now, actor.Id, "修改分级库访问权限", "sync", required ? "要求客户端令牌" : "允许公开只读");
        return new { RequireTokenForSync = required };
    });

    public void Sweep() => database.Run(db =>
    {
        var now = Now;
        db.Execute("DELETE FROM sessions WHERE expires_at <= $now", ("$now", now));
        return ProcessExpiredVotes(db, now);
    });

    private static bool ProcessExpiredVotes(Queries db, long now, bool publish = true)
    {
        var affected = db.All("""
            SELECT DISTINCT steam_id FROM votes
            WHERE expires_at <= $now AND revoked = 0 AND expired_processed = 0
            """, reader => reader.GetInt64(0), ("$now", now));
        if (affected.Count == 0)
            return false;
        MarkExpiredVotes(db, now);
        Recalculate(db, affected, now);
        if (publish)
            Publish(db, now);
        return true;
    }

    private static void MarkExpiredVotes(Queries db, long now) =>
        db.Execute("UPDATE votes SET expired_processed = 1 WHERE expires_at <= $now AND revoked = 0 AND expired_processed = 0",
            ("$now", now));

    private static void RecalculateMemberVotes(Queries db, long id, long now, bool publish = true)
    {
        var steamIds = db.All("SELECT steam_id FROM votes WHERE account_id = $id", reader => reader.GetInt64(0), ("$id", id));
        if (steamIds.Count == 0)
            return;
        Recalculate(db, steamIds, now);
        if (publish)
            Publish(db, now);
    }

    private static void Recalculate(Queries db, IEnumerable<long> steamIds, long now)
    {
        var settings = GetWeights(db);
        foreach (var steamId in steamIds)
        {
            var player = ReadPlayerVotes(db, now, steamId).SingleOrDefault();
            var score = player is null ? null : RatingEngine.Calculate(player.Ballots, settings, player.PinnedReason);
            if (score is null)
                db.Execute("DELETE FROM aggregates WHERE steam_id = $id", ("$id", steamId));
            else
                WriteScore(db, steamId, score, now);
        }
    }

    private static IReadOnlyList<PlayerVotes> ReadPlayerVotes(Queries db, long now, long? steamId = null)
    {
        const string select = """
            SELECT v.steam_id, latest.nickname, p.pinned_reason, v.account_id, a.roles, v.direction, v.reason,
                v.updated_at, context.map, context.server_name, context.seen_at
            FROM votes v JOIN accounts a ON a.id = v.account_id
            JOIN players_pool p ON p.steam_id = v.steam_id JOIN sightings latest ON latest.id = p.latest_sighting_id
            LEFT JOIN sightings context ON context.id = v.sighting_id
            WHERE a.is_disabled = 0 AND v.revoked = 0 AND v.expired_processed = 0
                AND (v.expires_at IS NULL OR v.expires_at > $now)
            """;
        var sql = select + (steamId.HasValue ? " AND v.steam_id = $steam" : "") + " ORDER BY v.steam_id";
        var grouped = new Dictionary<long, PlayerVotes>();
        db.All(sql, reader =>
        {
            var id = reader.GetInt64(0);
            if (!grouped.TryGetValue(id, out var group))
            {
                group = new PlayerVotes(id, reader.GetString(1), reader.GetString(2), []);
                grouped.Add(id, group);
            }
            var match = reader.IsDBNull(8) ? null : new MatchContext(reader.GetString(8), reader.GetString(9), reader.GetInt64(10));
            group.Ballots.Add(new ActiveVote(reader.GetInt64(3), (Role)reader.GetInt32(4),
                Enum.Parse<Direction>(reader.GetString(5)), reader.GetString(6), reader.GetInt64(7), match));
            return true;
        }, ("$now", now), ("$steam", steamId));
        return grouped.Values.ToArray();
    }

    private static RatedPlayer[] Grade(IReadOnlyList<PlayerVotes> voters, Weights settings) => voters
        .Select(player => new RatedPlayer(player.SteamId, player.Nickname,
            RatingEngine.Calculate(player.Ballots, settings, player.PinnedReason)!)).ToArray();

    private static Dictionary<string, int> Counts(IEnumerable<Tier> tiers)
    {
        var result = Enum.GetValues<Tier>().ToDictionary(tier => tier.ToString(), _ => 0, StringComparer.Ordinal);
        foreach (var tier in tiers)
            result[tier.ToString()]++;
        return result;
    }

    private static void WriteScore(Queries db, long steamId, Score score, long now) => db.Execute("""
        INSERT INTO aggregates (steam_id, tier, reason, positive_weight, negative_weight, vote_count,
            distinct_negative_matches, concentrated, updated_at)
        VALUES ($id, $tier, $reason, $positive, $negative, $count, $distinct, $concentrated, $now)
        ON CONFLICT(steam_id) DO UPDATE SET tier = excluded.tier, reason = excluded.reason,
            positive_weight = excluded.positive_weight, negative_weight = excluded.negative_weight,
            vote_count = excluded.vote_count, distinct_negative_matches = excluded.distinct_negative_matches,
            concentrated = excluded.concentrated, updated_at = excluded.updated_at
        """, ("$id", steamId), ("$tier", score.Tier.ToString()), ("$reason", score.Reason),
        ("$positive", score.PositiveWeight), ("$negative", score.NegativeWeight), ("$count", score.VoteCount),
        ("$distinct", score.DistinctNegativeMatches), ("$concentrated", score.ConcentratedSingleMatch), ("$now", now));

    private static Weights GetWeights(Queries db) => db.One("""
        SELECT creator_weight, owner_weight, admin_weight, evaluator_weight, red_threshold, orange_threshold,
            yellow_threshold, reliable_threshold FROM settings WHERE id = 1
        """, reader => new Weights(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3),
            reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7)))!;

    private static SyncState State(Queries db) => db.One("SELECT version, updated_at, require_token FROM settings WHERE id = 1",
        reader => new SyncState(reader.GetInt64(0), Utc(reader.GetInt64(1)), reader.GetBoolean(2)))!;

    private static long Publish(Queries db, long now) => db.One("""
        UPDATE settings SET version = version + 1, updated_at = $now WHERE id = 1 RETURNING version
        """, reader => reader.GetInt64(0), ("$now", now));

    private static void RequireSyncToken(Queries db, string? token)
    {
        if (State(db).RequireTokenForSync && TokenActor(db, token) is null)
            throw new ApiFailure(401, "分级库要求有效的客户端令牌。");
    }
}
