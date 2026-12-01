using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store
{
    private const int SightingLimit = 200;
    private const string PlayerNickname = "COALESCE(NULLIF(p.nickname, ''), s.nickname, CAST(p.steam_id AS TEXT))";
    private sealed record SightingRow(long Id, string? LocalTier, string LocalReason);
    private sealed record AutoVote(long SteamId, long SightingId, long SeenAt, Direction Direction, string Reason);
    private sealed record PlayerVotes(long SteamId, string Nickname, string PinnedReason, Tier? OverrideTier,
        string OverrideReason, List<ActiveVote> Ballots);
    private sealed record RatedPlayer(long SteamId, string Nickname, Score Score);

    public object UploadSightings(string? token, SightingRequest request) => database.Run(db =>
    {
        var actor = RequireVotingRole(RequireClientActor(db, token));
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
                entry.SteamId64 == request.ReporterSteamId64 || actor.SteamId64 == entry.SteamId64 ||
                !map.StartsWith("mvm_", StringComparison.OrdinalIgnoreCase))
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
        var publishedNickname = db.One($"""
            SELECT {PlayerNickname} FROM aggregates g JOIN players_pool p ON p.steam_id = g.steam_id
            LEFT JOIN sightings s ON s.id = p.latest_sighting_id WHERE p.steam_id = $steam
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
            INSERT INTO players_pool (steam_id, nickname, latest_sighting_id, updated_at) VALUES ($steam, $nick, $sighting, $seen)
            ON CONFLICT(steam_id) DO UPDATE SET latest_sighting_id = excluded.latest_sighting_id,
                nickname = COALESCE(NULLIF(excluded.nickname, ''), players_pool.nickname),
                updated_at = MAX(players_pool.updated_at, excluded.updated_at)
            WHERE players_pool.latest_sighting_id IS NULL OR ($seen, $sighting) >= (
                SELECT seen_at, id FROM sightings WHERE id = players_pool.latest_sighting_id
            )
            """, ("$steam", steamId), ("$sighting", sightingId), ("$seen", seen), ("$nick", nickname));

        if (publishedNickname is not null && publishedNickname != db.One($"""
            SELECT {PlayerNickname} FROM players_pool p LEFT JOIN sightings s ON s.id = p.latest_sighting_id
            WHERE p.steam_id = $steam
            """, reader => reader.GetString(0), ("$steam", steamId)))
            affected.Add(steamId);

        if (direction is { } resolved && (old is null || old.LocalTier != tier || old.LocalReason != reason))
        {
            if (!automatic.TryGetValue(steamId, out var current) || (seen, sightingId).CompareTo((current.SeenAt, current.SightingId)) >= 0)
                automatic[steamId] = new AutoVote(steamId, sightingId, seen, resolved, reason);
        }
    }

    public object Vote(string? session, VoteRequest request) => Authenticated(session, Voters,
        (db, actor, now) => SubmitVote(db, actor, now, request, useSighting: true));

    public object ClientVote(string? token, VoteRequest request) => database.Run(db =>
        SubmitVote(db, RequireVotingRole(RequireClientActor(db, token)), Now, request, useSighting: false));

    private static object SubmitVote(Queries db, Actor actor, long now, VoteRequest request, bool useSighting)
    {
        var direction = SetPlayerVote(db, actor, now, request, useSighting);
        var steamId = request.SteamId64;
        ProcessExpiredVotes(db, now, publish: false);
        Recalculate(db, [steamId], now);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "提交评价", Input.SteamId(steamId), $"{direction} · v{version}");
        return new { Version = version };
    }

    private static Direction SetPlayerVote(Queries db, Actor actor, long now, VoteRequest request, bool useSighting)
    {
        var steamId = request.SteamId64;
        if (!Input.IsSteamId(steamId))
            throw new ApiFailure(400, "请输入有效的 SteamID64。");
        if (actor.SteamId64 == steamId)
            throw new ApiFailure(400, "不能评价本人自己的 Steam 账号。");
        if (request.Direction is not { } direction)
            throw new ApiFailure(400, "请选择正面或负面评价。");

        var days = request.ExpiresInDays;
        if (days is not (null or 0) &&
            (direction != Direction.Negative || days is not (30 or 90 or 180)))
            throw new ApiFailure(400, "负面评价观察期可选永久、30、90 或 180 天。");

        db.Execute("""
            INSERT INTO players_pool (steam_id, nickname, updated_at) VALUES ($steam, $nick, $now)
            ON CONFLICT(steam_id) DO UPDATE SET nickname = COALESCE(NULLIF(excluded.nickname, ''), players_pool.nickname),
                updated_at = MAX(players_pool.updated_at, excluded.updated_at)
            """, ("$steam", steamId), ("$nick", Input.Text(request.Nickname, 128)), ("$now", now));
        var sightingId = useSighting ? db.One("""
            SELECT id FROM sightings WHERE steam_id = $steam AND account_id = $actor
            ORDER BY seen_at DESC, id DESC LIMIT 1
            """, reader => (long?)reader.GetInt64(0), ("$steam", steamId), ("$actor", actor.Id)) : null;
        long? expires = days is > 0 ? now + (long)TimeSpan.FromDays(days.Value).TotalMilliseconds : null;
        SaveVote(db, actor.Id, steamId, direction, Input.Text(request.Reason, 1000), now, expires, sightingId,
            Input.Text(request.Map, 128), Input.Text(request.Mission, 160));
        return direction;
    }

    public object RevokeVote(string? session, long steamId) => Authenticated(session, Voters,
        (db, actor, now) => RevokePlayerVote(db, actor, now, steamId));

    public object RevokeClientVote(string? token, long steamId) => database.Run(db =>
        RevokePlayerVote(db, RequireVotingRole(RequireClientActor(db, token)), Now, steamId));

    private static object RevokePlayerVote(Queries db, Actor actor, long now, long steamId)
    {
        RequirePlayer(db, steamId);
        if (!RevokeBallot(db, actor.Id, steamId, now))
            return new { Version = State(db).Version };
        ProcessExpiredVotes(db, now, publish: false);
        Recalculate(db, [steamId], now);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "撤销评价", Input.SteamId(steamId), $"v{version}");
        return new { Version = version };
    }

    private static bool RevokeBallot(Queries db, long actor, long steamId, long now) => db.Execute("""
        UPDATE votes SET revoked = 1, updated_at = $now
        WHERE steam_id = $steam AND account_id = $account AND revoked = 0
        """, ("$now", now), ("$steam", steamId), ("$account", actor)) != 0;

    public object PinReason(string? session, long steamId, ReasonRequest request) =>
        Authenticated(session, Managers, (db, actor, now) =>
        {
            RequirePlayer(db, steamId);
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

    private static void RequirePlayer(Queries db, long steamId)
    {
        if (!Input.IsSteamId(steamId) || !db.One("SELECT 1 FROM players_pool WHERE steam_id = $steam",
                reader => reader.GetBoolean(0), ("$steam", steamId)))
            throw new ApiFailure(400, "该玩家尚未进入玩家池。");
    }

    private static void SaveVote(Queries db, long account, long steamId, Direction direction, string reason,
        long now, long? expires, long? sightingId, string map = "", string mission = "") => db.Execute("""
            INSERT INTO votes (account_id, steam_id, direction, reason, updated_at, expires_at, sighting_id, map, mission)
            VALUES ($account, $steam, $direction, $reason, $now, $expires, $sighting, $map, $mission)
            ON CONFLICT(account_id, steam_id) DO UPDATE SET direction = excluded.direction, reason = excluded.reason,
                updated_at = excluded.updated_at, expires_at = excluded.expires_at, sighting_id = excluded.sighting_id,
                map = excluded.map, mission = excluded.mission, revoked = 0, expired_processed = 0
            """, ("$account", account), ("$steam", steamId), ("$direction", direction.ToString()),
            ("$reason", reason), ("$now", now), ("$expires", expires), ("$sighting", sightingId),
            ("$map", map), ("$mission", mission));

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
        return ReadSnapshot(db);
    });

    private static TierSnapshot ReadSnapshot(Queries db)
    {
        var state = State(db);
        return new TierSnapshot(state.Version, state.UpdatedAt, ReadRatings(db).Select(row => row.Item).ToArray());
    }

    private static List<(TierItem Item, bool IsOverride)> ReadRatings(Queries db) => db.All($"""
            SELECT g.steam_id, {PlayerNickname}, g.tier, g.reason, g.positive_weight, g.negative_weight, g.vote_count,
                g.updated_at, p.override_tier IS NOT NULL
            FROM aggregates g JOIN players_pool p ON g.steam_id = p.steam_id
            LEFT JOIN sightings s ON s.id = p.latest_sighting_id ORDER BY g.steam_id
            """, reader =>
        {
            var positive = reader.GetDouble(4);
            var negative = reader.GetDouble(5);
            return (new TierItem(reader.GetInt64(0), reader.GetString(1), Enum.Parse<Tier>(reader.GetString(2)),
                reader.GetString(3), positive, negative, positive - negative, reader.GetInt32(6), Utc(reader.GetInt64(7))),
                reader.GetBoolean(8));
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
        StoreWeights(db, settings);
        RebuildRatings(db, now, settings);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, "保存权重并发布", "weights",
            FormattableString.Invariant($"v{version} · {settings.CreatorWeight}/{settings.OwnerWeight}/{settings.AdminWeight}/{settings.EvaluatorWeight} · 阈值 {settings.RedThreshold}/{settings.OrangeThreshold}/{settings.YellowThreshold}/{settings.ReliableThreshold}"));
        return new { Version = version };
    });

    private static void StoreWeights(Queries db, Weights settings) => db.Execute("""
            UPDATE settings SET creator_weight = $creator, owner_weight = $owner,
                admin_weight = $admin, evaluator_weight = $evaluator, red_threshold = $red,
                orange_threshold = $orange, yellow_threshold = $yellow, reliable_threshold = $reliable WHERE id = 1
            """, ("$creator", settings.CreatorWeight), ("$owner", settings.OwnerWeight),
            ("$admin", settings.AdminWeight), ("$evaluator", settings.EvaluatorWeight), ("$red", settings.RedThreshold),
            ("$orange", settings.OrangeThreshold), ("$yellow", settings.YellowThreshold), ("$reliable", settings.ReliableThreshold));

    private static void RebuildRatings(Queries db, long now, Weights settings)
    {
        MarkExpiredVotes(db, now);
        db.Execute("DELETE FROM aggregates");
        foreach (var player in Grade(ReadPlayerVotes(db, now), settings))
            WriteScore(db, player.SteamId, player.Score, now);
    }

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
        db.Execute("DELETE FROM openid_states WHERE expires_at <= $now", ("$now", now));
        return ProcessExpiredVotes(db, now);
    });

    private static bool ProcessExpiredVotes(Queries db, long now, bool publish = true)
    {
        var affected = ExpireVotes(db, now);
        if (affected.Count == 0)
            return false;
        Recalculate(db, affected, now);
        if (publish)
            Publish(db, now);
        return true;
    }

    private static List<long> ExpireVotes(Queries db, long now)
    {
        var affected = db.All("""
            SELECT DISTINCT steam_id FROM votes
            WHERE expires_at <= $now AND revoked = 0 AND expired_processed = 0
            """, reader => reader.GetInt64(0), ("$now", now));
        if (affected.Count > 0)
            MarkExpiredVotes(db, now);
        return affected;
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
            var score = player is null ? null : ScorePlayer(player, settings);
            if (score is null)
                db.Execute("DELETE FROM aggregates WHERE steam_id = $id", ("$id", steamId));
            else
                WriteScore(db, steamId, score, now);
        }
    }

    private static IReadOnlyList<PlayerVotes> ReadPlayerVotes(Queries db, long now, long? steamId = null)
    {
        var sql = $"""
            SELECT p.steam_id, {PlayerNickname}, p.pinned_reason, p.override_tier, p.override_reason,
                v.account_id, a.roles, v.direction, v.reason, v.updated_at, context.map, context.server_name, context.seen_at
            FROM players_pool p
            LEFT JOIN sightings s ON s.id = p.latest_sighting_id
            LEFT JOIN votes v ON v.steam_id = p.steam_id AND v.revoked = 0 AND v.expired_processed = 0
                AND (v.expires_at IS NULL OR v.expires_at > $now)
                AND EXISTS (SELECT 1 FROM accounts voter WHERE voter.id = v.account_id
                    AND voter.is_disabled = 0 AND (voter.roles & $roles) != 0
                    AND (voter.steam_id IS NULL OR voter.steam_id <> v.steam_id))
            LEFT JOIN accounts a ON a.id = v.account_id
            LEFT JOIN sightings context ON context.id = v.sighting_id
            WHERE (v.account_id IS NOT NULL OR p.override_tier IS NOT NULL)
            """;
        if (steamId.HasValue)
            sql += " AND p.steam_id = $steam";
        var grouped = new Dictionary<long, PlayerVotes>();
        db.All(sql + " ORDER BY p.steam_id", reader =>
        {
            var id = reader.GetInt64(0);
            if (!grouped.TryGetValue(id, out var group))
            {
                var overrideTier = reader.IsDBNull(3) ? (Tier?)null : Enum.Parse<Tier>(reader.GetString(3));
                group = new PlayerVotes(id, reader.GetString(1), reader.GetString(2), overrideTier, reader.GetString(4), []);
                grouped.Add(id, group);
            }
            if (!reader.IsDBNull(5))
            {
                var match = reader.IsDBNull(10) ? null : new MatchContext(reader.GetString(10), reader.GetString(11), reader.GetInt64(12));
                group.Ballots.Add(new ActiveVote(reader.GetInt64(5), (Role)reader.GetInt32(6),
                    Enum.Parse<Direction>(reader.GetString(7)), reader.GetString(8), reader.GetInt64(9), match));
            }
            return true;
        }, ("$now", now), ("$steam", steamId), ("$roles", (int)Voters));
        return grouped.Values.ToArray();
    }

    private static RatedPlayer[] Grade(IReadOnlyList<PlayerVotes> voters, Weights settings) => voters
        .Select(player => new RatedPlayer(player.SteamId, player.Nickname, ScorePlayer(player, settings)!)).ToArray();

    private static Score? ScorePlayer(PlayerVotes player, Weights settings)
    {
        var score = RatingEngine.Calculate(player.Ballots, settings, player.PinnedReason);
        if (player.OverrideTier is not { } tier)
            return score;
        var reason = string.IsNullOrWhiteSpace(player.OverrideReason)
            ? score?.Reason ?? Input.Text(player.PinnedReason, 180)
            : player.OverrideReason;
        return score is null
            ? new Score(tier, reason, 0, 0, 0, 0, false)
            : score with { Tier = tier, Reason = reason };
    }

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
