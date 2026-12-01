using System.Text.Json;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store
{
    private sealed record ImportResult(bool DryRun, int Added, int Updated, int Skipped, long Version,
        int SkippedVotes = 0, int SkippedSightings = 0, int UnmatchedAccounts = 0,
        bool WeightsChanged = false, bool WeightsRetained = false);

    public object Import(string? session, RatingImportRequest request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        try
        {
            using var embedded = request.Data.ValueKind == JsonValueKind.String
                ? JsonDocument.Parse(request.Data.GetString()!.TrimStart('\uFEFF')) : null;
            var data = embedded?.RootElement ?? request.Data;
            if (data.ValueKind == JsonValueKind.Undefined)
                data = JsonSerializer.SerializeToElement(request.Package, TransferJson);

            return request.Mode switch
            {
                "backup_restore" => RestoreBackup(db, actor, now, data.Deserialize<RatingBackup>(TransferJson), request.DryRun),
                "external_override" => ImportOverrides(db, actor, now, ReadExternalRows(data), request.DryRun),
                _ => throw new ApiFailure(400, "请选择备份还原或外部名单覆盖。")
            };
        }
        catch (JsonException)
        {
            throw new ApiFailure(400, "导入文件不是有效的 JSON，或包含无效的字段值。");
        }
    }, commit: !request.DryRun);

    private static ExternalRating[]? ReadExternalRows(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array)
            return data.Deserialize<ExternalRating[]>(TransferJson);
        var package = data.Deserialize<ExternalRatings>(TransferJson);
        return package?.Items ?? (package?.Version == 1 ? package.Ratings : null);
    }

    private static ImportResult ImportOverrides(Queries db, Actor actor, long now, ExternalRating[]? rows, bool dryRun)
    {
        if (rows is not { Length: > 0 })
            throw new ApiFailure(400, "外部名单需要非空的 items，或客户端导出的 version 1 ratings。");
        var ids = new HashSet<long>();
        foreach (var row in rows)
        {
            if (row is null || !Input.IsSteamId(row.SteamId64) || row.Tier is not { } tier || !Enum.IsDefined(tier))
                throw new ApiFailure(400, "外部名单含无效的 SteamID64 或分级。");
            if (!ids.Add(row.SteamId64))
                throw new ApiFailure(400, $"外部名单中 SteamID64 {row.SteamId64} 重复。");
        }

        var added = 0;
        var affected = new HashSet<long>();
        foreach (var row in rows)
        {
            var existed = PlayerExists(db, row.SteamId64);
            var changed = db.Execute("""
                INSERT INTO players_pool (steam_id, nickname, override_tier, override_reason, override_by, override_at, updated_at)
                VALUES ($steam, $nick, $tier, $reason, $actor, $now, $now)
                ON CONFLICT(steam_id) DO UPDATE SET
                    nickname = COALESCE(NULLIF(excluded.nickname, ''), players_pool.nickname),
                    override_tier = excluded.override_tier, override_reason = excluded.override_reason,
                    override_by = excluded.override_by, override_at = excluded.override_at,
                    updated_at = MAX(players_pool.updated_at, excluded.updated_at)
                WHERE players_pool.override_tier IS NOT excluded.override_tier OR players_pool.override_reason <> excluded.override_reason
                    OR (excluded.nickname <> '' AND players_pool.nickname <> excluded.nickname)
                """, ("$steam", row.SteamId64), ("$nick", Input.Text(row.Nickname, 128)),
                ("$tier", row.Tier!.Value.ToString()), ("$reason", Input.Text(row.Reason, 180)), ("$actor", actor.Id), ("$now", now));
            if (changed == 0)
                continue;
            affected.Add(row.SteamId64);
            if (!existed)
                added++;
        }
        return CompleteImport(db, actor, now, "导入外部覆盖", dryRun, affected, added, rows.Length);
    }

    private static ImportResult RestoreBackup(Queries db, Actor actor, long now, RatingBackup? backup, bool dryRun)
    {
        ValidateBackup(backup);
        var players = backup!.Players!;
        var sightings = backup.Sightings ?? [];
        var votes = backup.Votes!;
        var accounts = sightings.Select(row => row.Account).Concat(votes.Select(row => row.Account))
            .Concat(players.Select(row => row.OverrideBy).OfType<BackupAccount>())
            .Distinct().ToDictionary(account => account, account => ResolveBackupAccount(db, account));
        var affected = new HashSet<long>();
        var sightingIds = new Dictionary<long, long>();
        var skippedSightings = 0;
        foreach (var row in sightings)
        {
            if (accounts[row.Account] is not { } accountId)
            {
                skippedSightings++;
                continue;
            }
            var existing = RestoreSighting(db, row, accountId, out var changed);
            sightingIds.Add(row.Id, existing);
            if (changed)
                affected.Add(row.SteamId64);
        }

        var added = 0;
        foreach (var row in players)
        {
            var existed = PlayerExists(db, row.SteamId64);
            var latest = row.LatestSightingId is { } id && sightingIds.TryGetValue(id, out var mapped)
                ? mapped : (long?)null;
            var overrideBy = row.OverrideBy is { } author ? accounts[author] : null;
            if (RestorePlayer(db, row, overrideBy, latest))
                affected.Add(row.SteamId64);
            if (!existed)
                added++;
        }

        var skippedVotes = 0;
        var voteKeys = new HashSet<(long Account, long Steam)>();
        foreach (var row in votes)
        {
            if (accounts[row.Account] is not { } accountId ||
                (row.SightingId is { } id && !sightingIds.ContainsKey(id)))
            {
                skippedVotes++;
                continue;
            }
            if (!voteKeys.Add((accountId, row.SteamId64)))
                throw new ApiFailure(400, $"备份中 SteamID64 {row.SteamId64} 有重复的成员评价。");
            var sightingId = row.SightingId is { } sourceId ? sightingIds[sourceId] : (long?)null;
            var restored = row with { ExpiredProcessed = row.ExpiredProcessed || !row.Revoked && row.ExpiresAt <= now };
            if (RestoreVote(db, restored, accountId, sightingId))
                affected.Add(row.SteamId64);
        }

        var weightsDiffer = backup.Weights != GetWeights(db);
        var weightsChanged = weightsDiffer && actor.IsCreator;
        return CompleteImport(db, actor, now, "还原评价备份", dryRun, affected, added, players.Length,
            weightsChanged ? backup.Weights : null) with
        {
            SkippedVotes = skippedVotes, SkippedSightings = skippedSightings,
            UnmatchedAccounts = accounts.Values.Count(id => id is null),
            WeightsRetained = weightsDiffer && !actor.IsCreator
        };
    }

    private static ImportResult CompleteImport(Queries db, Actor actor, long now, string action, bool dryRun,
        HashSet<long> affected, int added, int total, Weights? weights = null)
    {
        var updated = affected.Count - added;
        var skipped = total - affected.Count;
        var version = State(db).Version;
        if (!dryRun)
        {
            if (weights is not null)
            {
                StoreWeights(db, weights);
                RebuildRatings(db, now, weights);
                version = Publish(db, now);
            }
            else if (affected.Count > 0)
            {
                version = RecalculateAndPublish(db, affected, now);
            }
            Audit(db, now, actor.Id, action, "ratings", $"新增 {added} · 更新 {updated} · 跳过 {skipped} · v{version}");
        }
        return new ImportResult(dryRun, added, updated, skipped, version, WeightsChanged: weights is not null);
    }

    private static void ValidateBackup(RatingBackup? backup)
    {
        if (backup is not { SchemaVersion: BackupSchema, Weights: { } weights, Players: { } players, Votes: { } votes } ||
            backup.ExportedAt == default || !weights.IsValid())
            throw new ApiFailure(400, "备份需要 schemaVersion 1、导出时间、有效权重、玩家和评价数组。");

        var ids = new HashSet<long>();
        foreach (var row in players)
        {
            if (row is null || !Input.IsSteamId(row.SteamId64) || !ids.Add(row.SteamId64) ||
                !Fits(row.Nickname, 128) || !Fits(row.PinnedReason, 180) || !Fits(row.OverrideReason, 180) ||
                row.OverrideTier is { } tier && !Enum.IsDefined(tier) ||
                row.OverrideBy is not null && !ValidAccount(row.OverrideBy) ||
                !ValidTime(row.UpdatedAt) || row.OverrideAt is { } time && !ValidTime(time))
                throw new ApiFailure(400, "备份中有无效或重复的玩家资料。");
        }

        var contexts = new Dictionary<long, long>();
        foreach (var row in backup.Sightings ?? [])
        {
            if (row is null || row.Id <= 0 || !ids.Contains(row.SteamId64) || !contexts.TryAdd(row.Id, row.SteamId64) ||
                !Input.IsSteamId(row.ReporterSteamId64) || row.ReporterSteamId64 == row.SteamId64 ||
                !ValidAccount(row.Account) || !ValidTime(row.SeenAt) || !Fits(row.Nickname, 128) ||
                !Fits(row.Map, 128) || !Fits(row.Mission, 160) || !Fits(row.ServerName, 160) ||
                !Fits(row.LocalReason, 1000) || row.LocalTier is not (null or "Red" or "Orange" or "Yellow" or "Green"))
                throw new ApiFailure(400, "备份中有无效或重复的对局记录。");
        }

        foreach (var row in players)
            if (row.LatestSightingId is { } id && contexts.GetValueOrDefault(id) != row.SteamId64)
                throw new ApiFailure(400, "备份中的玩家引用了无效对局。");

        var voteKeys = new HashSet<(BackupAccount Account, long Steam)>();
        foreach (var row in votes)
        {
            if (row is null || !ids.Contains(row.SteamId64) || !ValidAccount(row.Account) ||
                !voteKeys.Add((row.Account, row.SteamId64)) || !Enum.IsDefined(row.Direction) ||
                !Fits(row.Reason, 1000) || !Fits(row.Map, 128) || !Fits(row.Mission, 160) ||
                !ValidTime(row.UpdatedAt) || row.ExpiresAt is { } expires && !ValidTime(expires) ||
                row.SightingId is { } id && contexts.GetValueOrDefault(id) != row.SteamId64)
                throw new ApiFailure(400, "备份中有无效或重复的评价记录。");
        }
    }

    private static bool Fits(string? value, int limit) => value is not null && value.Length <= limit;

    private static bool ValidAccount(BackupAccount? account) => account is { Username: { Length: >= 2 and <= 40 } } &&
        UserNamePattern.IsMatch(account.Username) && (account.SteamId64 is null || Input.IsSteamId(account.SteamId64.Value));

    private static bool ValidTime(long time) => time >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() &&
        time <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private static long? ResolveBackupAccount(Queries db, BackupAccount account) => account.SteamId64 is { } steamId
        ? db.One("SELECT id FROM accounts WHERE steam_id = $steam", row => (long?)row.GetInt64(0), ("$steam", steamId))
        : db.One("SELECT id FROM accounts WHERE username = $name AND steam_id IS NULL",
            row => (long?)row.GetInt64(0), ("$name", account.Username));

    private static bool PlayerExists(Queries db, long steamId) =>
        db.One("SELECT 1 FROM players_pool WHERE steam_id = $steam", row => row.GetBoolean(0), ("$steam", steamId));

    private static long RestoreSighting(Queries db, BackupSighting row, long accountId, out bool changed)
    {
        var fields = new (string, object?)[]
        {
            ("$account", accountId), ("$reporter", row.ReporterSteamId64), ("$steam", row.SteamId64),
            ("$map", row.Map), ("$mission", row.Mission), ("$server", row.ServerName), ("$seen", row.SeenAt)
        };
        var written = db.One("""
            INSERT INTO sightings (account_id, reporter_steam_id, steam_id, nickname, map, mission, server_name, seen_at,
                local_tier, local_reason)
            VALUES ($account, $reporter, $steam, $nick, $map, $mission, $server, $seen, $tier, $reason)
            ON CONFLICT(account_id, reporter_steam_id, steam_id, map, mission, server_name, seen_at) DO UPDATE SET
                nickname = excluded.nickname, local_tier = excluded.local_tier, local_reason = excluded.local_reason
            WHERE sightings.nickname <> excluded.nickname OR sightings.local_tier IS NOT excluded.local_tier
                OR sightings.local_reason <> excluded.local_reason
            RETURNING id
            """, record => (long?)record.GetInt64(0),
            [.. fields, ("$nick", row.Nickname), ("$tier", row.LocalTier), ("$reason", row.LocalReason)]);
        changed = written.HasValue;
        return written ?? db.One("""
            SELECT id FROM sightings WHERE account_id = $account AND reporter_steam_id = $reporter AND steam_id = $steam
                AND map = $map AND mission = $mission AND server_name = $server AND seen_at = $seen
            """, record => record.GetInt64(0), fields);
    }

    private static bool RestorePlayer(Queries db, BackupPlayer row, long? overrideBy, long? incomingLatest)
    {
        var latest = db.One("""
            SELECT id FROM sightings WHERE id = $sighting OR id = (
                SELECT latest_sighting_id FROM players_pool WHERE steam_id = $steam
            )
            ORDER BY seen_at DESC, id DESC LIMIT 1
            """, record => (long?)record.GetInt64(0), ("$sighting", incomingLatest), ("$steam", row.SteamId64));
        return db.Execute("""
            INSERT INTO players_pool (steam_id, nickname, pinned_reason, override_tier, override_reason, override_by,
                override_at, updated_at, latest_sighting_id)
            VALUES ($steam, $nick, $pin, $tier, $reason, $by, $at, $updated, $latest)
            ON CONFLICT(steam_id) DO UPDATE SET nickname = excluded.nickname, pinned_reason = excluded.pinned_reason,
                override_tier = excluded.override_tier, override_reason = excluded.override_reason,
                override_by = excluded.override_by, override_at = excluded.override_at,
                updated_at = excluded.updated_at, latest_sighting_id = excluded.latest_sighting_id
            WHERE players_pool.nickname <> excluded.nickname OR players_pool.pinned_reason <> excluded.pinned_reason
                OR players_pool.override_tier IS NOT excluded.override_tier OR players_pool.override_reason <> excluded.override_reason
                OR players_pool.override_by IS NOT excluded.override_by OR players_pool.override_at IS NOT excluded.override_at
                OR players_pool.updated_at <> excluded.updated_at OR players_pool.latest_sighting_id IS NOT excluded.latest_sighting_id
            """, ("$steam", row.SteamId64), ("$nick", row.Nickname), ("$pin", row.PinnedReason),
            ("$tier", row.OverrideTier?.ToString()), ("$reason", row.OverrideReason), ("$by", overrideBy),
            ("$at", row.OverrideAt), ("$updated", row.UpdatedAt), ("$latest", latest)) != 0;
    }

    private static bool RestoreVote(Queries db, BackupVote row, long accountId, long? sightingId) => db.Execute("""
        INSERT INTO votes (account_id, steam_id, direction, reason, updated_at, expires_at, revoked, expired_processed,
            sighting_id, map, mission)
        VALUES ($actor, $steam, $direction, $reason, $updated, $expires, $revoked, $processed, $sighting, $map, $mission)
        ON CONFLICT(account_id, steam_id) DO UPDATE SET
            direction = excluded.direction, reason = excluded.reason, updated_at = excluded.updated_at,
            expires_at = excluded.expires_at, revoked = excluded.revoked, expired_processed = excluded.expired_processed,
            sighting_id = excluded.sighting_id, map = excluded.map, mission = excluded.mission
        WHERE votes.direction <> excluded.direction OR votes.reason <> excluded.reason OR votes.updated_at <> excluded.updated_at
            OR votes.expires_at IS NOT excluded.expires_at OR votes.revoked <> excluded.revoked
            OR votes.expired_processed <> excluded.expired_processed OR votes.sighting_id IS NOT excluded.sighting_id
            OR votes.map <> excluded.map OR votes.mission <> excluded.mission
        """, ("$actor", accountId), ("$steam", row.SteamId64), ("$direction", row.Direction.ToString()),
        ("$reason", row.Reason), ("$updated", row.UpdatedAt), ("$expires", row.ExpiresAt), ("$revoked", row.Revoked),
        ("$processed", row.ExpiredProcessed), ("$sighting", sightingId), ("$map", row.Map), ("$mission", row.Mission)) != 0;
}
