using System.Text.Json.Serialization;

namespace Tf2MvmCloudAdmin;

internal sealed record MemberBatchRequest(string? Action, long[]? MemberIds, Role[]? Roles);
internal sealed record PlayerBatchRequest(string? Action,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long[]? SteamIds,
    Direction? Direction, string? Reason, int? ExpiresInDays);

internal sealed partial class Store
{
    private const int BatchLimit = 5000;

    public object ClientVoteBatch(string? token, ClientVoteBatchRequest request) => database.Run(db =>
    {
        var actor = RequireVotingRole(RequireClientActor(db, token));
        if (request.Items is not { Count: >= 1 and <= BatchLimit } items)
            throw new ApiFailure(400, $"请提交 1 至 {BatchLimit} 条评价。");

        var now = Now;
        var affected = new HashSet<long>();
        foreach (var item in items)
        {
            if (item is null || !Input.IsSteamId(item.SteamId64))
                throw new ApiFailure(400, "请输入有效的 SteamID64。");
            if (!affected.Add(item.SteamId64))
                throw new ApiFailure(400, "批量评价不能包含重复的 SteamID64。");
            SetPlayerVote(db, actor, now,
                new VoteRequest(item.SteamId64, item.Direction, item.Reason, item.ExpiresInDays, item.Nickname, null, null),
                useSighting: false);
        }
        var version = RecalculateAndPublish(db, affected, now);
        Audit(db, now, actor.Id, "批量提交评价", "", $"{items.Count} 条 · v{version}");
        return new { Submitted = items.Count, Version = version };
    });

    public object DeleteMember(string? session, long id) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var affected = new HashSet<long>();
        var target = DeleteMemberRows(db, actor, id, affected);
        var version = RecalculateAndPublish(db, affected, now);
        Audit(db, now, actor.Id, "删除成员", id.ToString(), $"{target.DisplayName} · v{version}");
        return new { Version = version };
    });

    public object BatchMembers(string? session, MemberBatchRequest request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        if (request.Action is not ("set_roles" or "disable" or "enable" or "delete"))
            throw new ApiFailure(400, "成员批量操作无效。");
        var ids = BatchIds(request.MemberIds, id => id > 0);
        var changingRoles = request.Action == "set_roles";
        var roles = changingRoles ? Roles.Parse(request.Roles) : Role.None;
        if (changingRoles)
            CheckGrant(actor, roles);

        var affected = new HashSet<long>();
        var changed = new List<long>();
        foreach (var id in ids)
        {
            if (request.Action == "delete")
            {
                DeleteMemberRows(db, actor, id, affected, missingStatus: 400);
                changed.Add(id);
                continue;
            }
            var target = ManageableMember(db, actor, id, missingStatus: 400);
            if (changingRoles)
            {
                if (target.Actor.Roles == roles)
                    continue;
                if ((roles & Role.Creator) == 0)
                    ProtectLastCreator(db, target);
                db.Execute("UPDATE accounts SET roles = $roles WHERE id = $id", ("$roles", (int)roles), ("$id", id));
            }
            else
            {
                var disabled = request.Action == "disable";
                if (target.Disabled == disabled)
                    continue;
                SetMemberDisabled(db, target, disabled);
            }
            changed.Add(id);
            affected.UnionWith(db.All("SELECT steam_id FROM votes WHERE account_id = $id",
                reader => reader.GetInt64(0), ("$id", id)));
        }
        return FinishBatch(db, actor, now, "批量管理成员", request.Action, changed, affected);
    });

    private static Actor DeleteMemberRows(Queries db, Actor actor, long id, HashSet<long> affected, int missingStatus = 404)
    {
        if (id == actor.Id && !actor.IsCreator)
            throw new ApiFailure(409, "不能删除当前登录账号。");
        var target = ManageableMember(db, actor, id, missingStatus);
        ProtectLastCreator(db, target);
        if (id == actor.Id)
            throw new ApiFailure(409, "不能删除当前登录账号。");

        affected.UnionWith(db.All("""
            SELECT steam_id FROM votes WHERE account_id = $id
                OR sighting_id IN (SELECT id FROM sightings WHERE account_id = $id)
            """, reader => reader.GetInt64(0), ("$id", id)));
        db.Execute("""
            UPDATE players_pool SET override_by = NULL WHERE override_by = $id;
            UPDATE audit SET actor_id = NULL WHERE actor_id = $id;
            DELETE FROM sessions WHERE account_id = $id;
            DELETE FROM votes WHERE account_id = $id;
            UPDATE votes SET sighting_id = NULL WHERE sighting_id IN (SELECT id FROM sightings WHERE account_id = $id);
            DELETE FROM sightings WHERE account_id = $id;
            DELETE FROM accounts WHERE id = $id;
            """, ("$id", id));
        return target.Actor;
    }

    public object BatchPlayers(string? session, PlayerBatchRequest request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        if (request.Action is not ("vote" or "revoke_vote" or "clear_override" or "delete_players"))
            throw new ApiFailure(400, "玩家批量操作无效。");
        var ids = BatchIds(request.SteamIds, Input.IsSteamId);
        if (request.Action != "vote")
            foreach (var id in ids)
                RequirePlayer(db, id);

        var changed = new List<long>();
        var affected = new HashSet<long>();
        foreach (var id in ids)
        {
            switch (request.Action)
            {
                case "vote":
                    SetPlayerVote(db, actor, now,
                        new VoteRequest(id, request.Direction, request.Reason, request.ExpiresInDays, null, null, null),
                        useSighting: true);
                    break;
                case "revoke_vote":
                    if (!RevokeBallot(db, actor.Id, id, now))
                        continue;
                    break;
                case "clear_override":
                    var cleared = db.Execute("""
                        UPDATE players_pool SET override_tier = NULL, override_reason = '', override_by = NULL,
                            override_at = NULL, updated_at = MAX(updated_at, $now)
                        WHERE steam_id = $steam AND override_tier IS NOT NULL
                        """, ("$steam", id), ("$now", now));
                    if (cleared == 0)
                        continue;
                    break;
                case "delete_players":
                    db.Execute("""
                        DELETE FROM votes WHERE steam_id = $steam;
                        DELETE FROM aggregates WHERE steam_id = $steam;
                        DELETE FROM players_pool WHERE steam_id = $steam;
                        DELETE FROM sightings WHERE steam_id = $steam;
                        """, ("$steam", id));
                    break;
            }
            changed.Add(id);
            if (request.Action != "delete_players")
                affected.Add(id);
        }
        return FinishBatch(db, actor, now, "批量管理玩家", request.Action, changed, affected);
    });

    private static long[] BatchIds(long[]? ids, Func<long, bool> valid)
    {
        if (ids is not { Length: >= 1 and <= BatchLimit } || ids.Any(id => !valid(id)))
            throw new ApiFailure(400, $"请选择 1 至 {BatchLimit} 个有效目标。");
        return ids.Distinct().ToArray();
    }

    private static long RecalculateAndPublish(Queries db, HashSet<long> affected, long now)
    {
        affected.UnionWith(ExpireVotes(db, now));
        Recalculate(db, affected, now);
        return Publish(db, now);
    }

    private static object FinishBatch(Queries db, Actor actor, long now, string auditAction, string action,
        List<long> changed, HashSet<long> affected)
    {
        if (changed.Count == 0)
            return new { Changed = 0, Version = State(db).Version };
        var version = RecalculateAndPublish(db, affected, now);
        Audit(db, now, actor.Id, auditAction, string.Join(',', changed), $"{action} · {changed.Count} 条 · v{version}");
        return new { Changed = changed.Count, Version = version };
    }
}
