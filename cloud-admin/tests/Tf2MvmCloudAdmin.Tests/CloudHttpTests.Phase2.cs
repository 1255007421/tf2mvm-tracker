using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Tf2MvmCloudAdmin.Tests;

public sealed partial class CloudHttpTests
{
    private const string MemberBatchRoute = "/api/admin/members/batch";
    private const string PlayerBatchRoute = "/api/admin/players/batch";
    private const string ImportRoute = "/api/admin/import";
    private const string BackupRoute = "/api/admin/export?format=json&scope=backup";

    [Fact]
    public async Task OwnerBatchMemberWritesRollBackOnForbiddenTargetAndPublishOnlyOnce()
    {
        var owner = await SignIn(await Create(_creator, "owner", "Owner"));
        var first = await Create(_creator, "first", "Evaluator");
        var second = await Create(_creator, "second", "Evaluator");
        var firstBrowser = await SignIn(first);
        await Vote(firstBrowser, Player, "Negative", "首票");
        await Vote(await SignIn(second), Player, "Negative", "次票");
        var before = await Meta();

        await Expect(owner, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.Forbidden,
            new { action = "disable", memberIds = new[] { first.Id, _creatorAccount.Id } });
        Assert.Equal(before, await Meta());
        await Expect(firstBrowser, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(_anonymous, "/api/client/me", HttpMethod.Get, HttpStatusCode.OK, token: first.Token);
        Assert.Equal(2, Assert.Single((await Snapshot()).Items).VoteCount);

        var disabled = await Json(owner, MemberBatchRoute, HttpMethod.Post,
            new { action = "disable", memberIds = new[] { first.Id, second.Id } });
        Assert.Equal(2, disabled.GetProperty("changed").GetInt32());
        Assert.Equal(before.Version + 1, disabled.GetProperty("version").GetInt64());
        Assert.Empty((await Snapshot()).Items);
        await Expect(_anonymous, "/api/client/me", HttpMethod.Get, HttpStatusCode.Unauthorized, token: first.Token);
        var enabled = await Json(owner, MemberBatchRoute, HttpMethod.Post,
            new { action = "enable", memberIds = new[] { first.Id, second.Id } });
        Assert.Equal(before.Version + 2, enabled.GetProperty("version").GetInt64());
        Assert.Equal(2, Assert.Single((await Snapshot()).Items).VoteCount);

        var demoted = await Json(owner, MemberBatchRoute, HttpMethod.Post,
            new { action = "set_roles", memberIds = new[] { first.Id, second.Id }, roles = Array.Empty<string>() });
        Assert.Equal(before.Version + 3, demoted.GetProperty("version").GetInt64());
        Assert.Empty((await Snapshot()).Items);
        var audit = await Json(_creator, "/api/admin/audit");
        Assert.Equal(3, audit.GetProperty("items").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "批量管理成员"));
    }

    [Fact]
    public async Task BatchCannotRemoveAllCreatorsOrIncludeAnUnknownMember()
    {
        var otherCreator = await Create(_creator, "second-creator", "Creator");
        var otherBrowser = await SignIn(otherCreator);
        var before = await Meta();
        await Expect(_creator, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.Conflict,
            new { action = "disable", memberIds = new[] { otherCreator.Id, _creatorAccount.Id } });
        await Expect(otherBrowser, "/api/admin/weights", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(_creator, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "set_roles", memberIds = new[] { otherCreator.Id, long.MaxValue }, roles = new[] { "Evaluator" } });
        await Expect(otherBrowser, "/api/admin/weights", HttpMethod.Get, HttpStatusCode.OK);
        Assert.Equal(before, await Meta());
    }

    [Fact]
    public async Task BatchPlayerVoteAndRevokeAreAtomicAndDoNotRevokeOtherMembers()
    {
        var owner = await SignIn(await Create(_creator, "owner", "Owner"));
        var admin = await SignIn(await Create(_creator, "admin", "Admin"));
        var eval = await SignIn(await Create(_creator, "evaluator", "Evaluator"));
        await Vote(_creator, Player, "Positive", "独立评价");
        var before = await Meta();
        var vote = new { action = "vote", steamIds = new[] { Player.ToString(), Other.ToString() }, direction = "Negative", expiresInDays = 90 };
        await Expect(admin, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.Forbidden, vote);
        await Expect(eval, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.Forbidden, vote);
        await Expect(owner, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "vote", steamIds = new[] { Other, SteamBase }, direction = "Negative" });
        await Expect(owner, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "vote", steamIds = Enumerable.Repeat(Player, 5001), direction = "Negative" });
        Assert.Equal(before, await Meta());

        var applied = await Json(owner, PlayerBatchRoute, HttpMethod.Post, vote);
        Assert.Equal(2, applied.GetProperty("changed").GetInt32());
        Assert.Equal(before.Version + 1, applied.GetProperty("version").GetInt64());
        Assert.Equal(2, (await Snapshot()).Items.Single(row => row.SteamId64 == Player).VoteCount);
        var revoked = await Json(owner, PlayerBatchRoute, HttpMethod.Post,
            new { action = "revoke_vote", steamIds = new[] { Player, Other } });
        Assert.Equal(before.Version + 2, revoked.GetProperty("version").GetInt64());
        var remaining = Assert.Single((await Snapshot()).Items);
        Assert.Equal(Player, remaining.SteamId64);
        Assert.Equal(1, remaining.VoteCount);
    }

    [Fact]
    public async Task BatchDeleteSafelyRemovesPlayerAndDependentRows()
    {
        await Sightings(_creatorAccount, Entry(Player, "Red"), Entry(Other, "Green"));
        var before = await Meta();
        await Expect(_creator, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "delete_players", steamIds = new[] { Player, SteamBase + 900 } });
        Assert.Equal(before, await Meta());
        var deleted = await Json(_creator, PlayerBatchRoute, HttpMethod.Post,
            new { action = "delete_players", steamIds = new[] { Player } });
        Assert.Equal(before.Version + 1, deleted.GetProperty("version").GetInt64());
        Assert.Equal(Other, Assert.Single((await Snapshot()).Items).SteamId64);
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$steam", Player);
        foreach (var table in new[] { "votes", "aggregates", "players_pool", "sightings" })
        {
            command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE steam_id = $steam";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        command.CommandText = "PRAGMA foreign_key_check";
        Assert.Null(command.ExecuteScalar());
    }

    [Fact]
    public async Task CsvUsesBomAndEscapesFormulaPrefixesAndQuotedValues()
    {
        var admin = await SignIn(await Create(_creator, "admin", "Admin"));
        var evaluator = await SignIn(await Create(_creator, "evaluator", "Evaluator"));
        const string path = "/api/admin/export?format=csv";
        await Expect(_anonymous, path, HttpMethod.Get, HttpStatusCode.Unauthorized);
        await Expect(evaluator, path, HttpMethod.Get, HttpStatusCode.Forbidden);
        var nicknames = new[] { "=1+1", "+prefix", "-prefix", "@prefix", "\tplain", "\rplain", "name, \"quoted\"" };
        await Json(_creator, PlayerBatchRoute, HttpMethod.Post, new
        {
            action = "vote", steamIds = Enumerable.Range(0, nicknames.Length).Select(index => Player + index),
            direction = "Positive"
        });
        using (var connection = OpenDatabase())
        using (var update = connection.CreateCommand())
        {
            update.CommandText = "UPDATE players_pool SET nickname = $nick WHERE steam_id = $steam";
            var steam = update.Parameters.AddWithValue("$steam", Player);
            var nick = update.Parameters.AddWithValue("$nick", "");
            for (var index = 0; index < nicknames.Length; index++)
            {
                steam.Value = Player + index;
                nick.Value = nicknames[index];
                update.ExecuteNonQuery();
            }
        }
        using var download = await admin.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("text/csv", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        var bytes = await download.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, bytes[..3]);
        var csv = Encoding.UTF8.GetString(bytes[3..]);
        Assert.StartsWith("SteamId64,Nickname,Tier,Reason,PositiveWeight,NegativeWeight,NetScore,VoteCount,Source,UpdatedAt\r\n", csv);
        foreach (var value in new[] { "'=1+1", "'+prefix", "'-prefix", "'@prefix", "\"'\tplain\"", "\"'\rplain\"", "\"name, \"\"quoted\"\"\"" })
            Assert.Contains(value, csv);
        Assert.Contains(",Votes,", csv);
    }

    [Fact]
    public async Task ExternalImportPreviewsBothFormatsThenClearOverrideRestoresVoting()
    {
        await Vote(_creator, Player, "Negative", "原始评价");
        var owner = await SignIn(await Create(_creator, "owner", "Owner"));
        var admin = await SignIn(await Create(_creator, "admin", "Admin"));
        var before = await Meta();
        // Match the WPF package, including an exact numeric SteamID64 above 2^53.
        var localFile = JsonSerializer.Serialize(new
        {
            version = 1, exportedAt = _clock.GetUtcNow(),
            ratings = new[] { new { steamId64 = Player, nickname = "导入昵称", tier = "Green", reason = "本地评价" } }
        });
        var previewBody = new { mode = "external_override", dryRun = true, data = localFile };
        await Expect(admin, ImportRoute, HttpMethod.Post, HttpStatusCode.Forbidden, previewBody);
        var preview = await Json(owner, ImportRoute, HttpMethod.Post, previewBody);
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(0, preview.GetProperty("added").GetInt32());
        Assert.Equal(1, preview.GetProperty("updated").GetInt32());
        Assert.Equal(before, await Meta());
        Assert.Equal(ClientTier.Yellow, Assert.Single((await Snapshot()).Items).Tier);

        var applied = await Json(owner, ImportRoute, HttpMethod.Post,
            new { mode = previewBody.mode, dryRun = false, data = localFile });
        Assert.Equal(before.Version + 1, applied.GetProperty("version").GetInt64());
        var overruled = Assert.Single((await Snapshot()).Items);
        Assert.Equal(Player, overruled.SteamId64);
        Assert.Equal(ClientTier.Green, overruled.Tier);
        Assert.Equal("本地评价", overruled.Reason);
        Assert.Equal(1, overruled.VoteCount);
        var cleared = await Json(owner, PlayerBatchRoute, HttpMethod.Post, new { action = "clear_override", steamIds = new[] { Player } });
        Assert.Equal(before.Version + 2, cleared.GetProperty("version").GetInt64());
        Assert.Equal("原始评价", Assert.Single((await Snapshot()).Items).Reason);

        var generic = await Json(owner, ImportRoute, HttpMethod.Post, new
        {
            mode = "external_override", dryRun = true, items = new[] { new { steamId64 = Other.ToString(), tier = "Reliable" } }
        });
        Assert.Equal(1, generic.GetProperty("added").GetInt32());
        Assert.Single((await Snapshot()).Items);
        await Expect(owner, ImportRoute, HttpMethod.Post, HttpStatusCode.BadRequest, new
        {
            mode = "external_override", items = new[] { new { steamId64 = Other, tier = "Green" }, new { steamId64 = SteamBase, tier = "Red" } }
        });
        Assert.Single((await Snapshot()).Items);
    }

    [Fact]
    public async Task BackupPreviewAndRestoreRoundTripVotesAndSightingsWithoutReplacingUnrelatedPlayers()
    {
        var admin = await SignIn(await Create(_creator, "admin", "Admin"));
        var owner = await SignIn(await Create(_creator, "owner", "Owner"));
        await Sightings(_creatorAccount, Entry(Player, "Red"));
        await Expect(_creator, $"/api/players/{Player}/pinned-reason", HttpMethod.Put, HttpStatusCode.OK, new { reason = "置顶" });
        await Json(owner, ImportRoute, HttpMethod.Post, new
        {
            mode = "external_override", items = new[] { new { steamId64 = Player, tier = "Reliable", reason = "覆盖" } }
        });
        await Json(_creator, "/api/admin/weights", HttpMethod.Put, WeightBody(8));
        var backup = await Json(admin, BackupRoute);
        Assert.Equal(1, backup.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(8, backup.GetProperty("weights").GetProperty("creatorWeight").GetDouble());
        var playerRow = Assert.Single(backup.GetProperty("players").EnumerateArray());
        Assert.Equal(Player.ToString(), playerRow.GetProperty("steamId64").GetString());
        Assert.Equal("置顶", playerRow.GetProperty("pinnedReason").GetString());
        Assert.Equal("覆盖", playerRow.GetProperty("overrideReason").GetString());
        Assert.Single(backup.GetProperty("votes").EnumerateArray());
        Assert.Single(backup.GetProperty("sightings").EnumerateArray());
        Assert.False(backup.TryGetProperty("accounts", out _));
        var snapshot = await Json(admin, "/api/admin/export?format=json&scope=snapshot");
        Assert.Equal("Reliable", Assert.Single(snapshot.GetProperty("items").EnumerateArray()).GetProperty("tier").GetString());
        var portable = JsonNode.Parse(backup.GetRawText())!;
        // Sighting IDs in a backup belong to its source database.
        portable["players"]![0]!["latestSightingId"] = 9000;
        portable["votes"]![0]!["sightingId"] = 9000;
        portable["sightings"]![0]!["id"] = 9000;

        await Json(_creator, PlayerBatchRoute, HttpMethod.Post, new { action = "delete_players", steamIds = new[] { Player } });
        await Vote(_creator, Other, "Positive", "保留这票");
        await Json(_creator, "/api/admin/weights", HttpMethod.Put, WeightBody());
        var before = await Meta();
        var preview = await Json(owner, ImportRoute, HttpMethod.Post, new { mode = "backup_restore", dryRun = true, data = portable });
        Assert.Equal(1, preview.GetProperty("added").GetInt32());
        Assert.True(preview.GetProperty("weightsRetained").GetBoolean());
        Assert.Equal(before, await Meta());
        Assert.Equal(Other, Assert.Single((await Snapshot()).Items).SteamId64);

        var restored = await Json(_creator, ImportRoute, HttpMethod.Post, new { mode = "backup_restore", data = portable });
        Assert.Equal(before.Version + 1, restored.GetProperty("version").GetInt64());
        Assert.True(restored.GetProperty("weightsChanged").GetBoolean());
        var ratings = await Snapshot();
        var rated = ratings.Items.Single(row => row.SteamId64 == Player);
        Assert.Equal(ClientTier.Reliable, rated.Tier);
        Assert.Equal("覆盖", rated.Reason);
        Assert.Equal(8, rated.NegativeWeight);
        Assert.Contains(ratings.Items, row => row.SteamId64 == Other);
        var detail = await Json(_creator, $"/api/players/{Player}");
        Assert.Equal(1, detail.GetProperty("sightings").GetProperty("total").GetInt32());
        Assert.Equal("置顶", detail.GetProperty("pinnedReason").GetString());
        var restoredContext = detail.GetProperty("ownVote").GetProperty("sightingId").GetInt64();
        Assert.NotEqual(9000L, restoredContext);
        var onlySighting = Assert.Single(detail.GetProperty("sightings").GetProperty("items").EnumerateArray());
        Assert.Equal(onlySighting.GetProperty("id").GetInt64(), restoredContext);

        var replay = await Json(_creator, ImportRoute, HttpMethod.Post, new { mode = "backup_restore", data = portable });
        Assert.Equal(1, replay.GetProperty("skipped").GetInt32());
        Assert.Equal(before.Version + 1, replay.GetProperty("version").GetInt64());

        var tampered = JsonNode.Parse(backup.GetRawText())!;
        tampered["players"]![0]!["steamId64"] = SteamBase;
        await Expect(_creator, ImportRoute, HttpMethod.Post, HttpStatusCode.BadRequest, new { mode = "backup_restore", data = tampered });
        Assert.Equal(before.Version + 1, (await Meta()).Version);
    }

    [Fact]
    public async Task BackupReportIdentifiesMissingAuthorsWithoutReassigningTheirVotes()
    {
        await Sightings(_creatorAccount, Entry(Player, "Red"));
        var backup = await Json(_creator, BackupRoute);
        var portable = JsonNode.Parse(backup.GetRawText())!;
        portable["votes"]![0]!["account"]!["username"] = "missing-author";
        portable["sightings"]![0]!["account"]!["username"] = "missing-author";
        await Json(_creator, PlayerBatchRoute, HttpMethod.Post, new { action = "delete_players", steamIds = new[] { Player } });
        var restored = await Json(_creator, ImportRoute, HttpMethod.Post, new { mode = "backup_restore", data = portable });
        Assert.Equal(1, restored.GetProperty("added").GetInt32());
        Assert.Equal(1, restored.GetProperty("unmatchedAccounts").GetInt32());
        Assert.Equal(1, restored.GetProperty("skippedVotes").GetInt32());
        Assert.Equal(1, restored.GetProperty("skippedSightings").GetInt32());
        var player = await Json(_creator, $"/api/players/{Player}");
        Assert.Equal(0, player.GetProperty("votes").GetProperty("total").GetInt32());
        Assert.Equal(0, player.GetProperty("sightings").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ImportBodyLimitAllowsMoreThanNormalRoutes()
    {
        var file = new string(' ', 1024 * 1024 + 100) + "{\"items\":[{\"steamId64\":\"" + Player + "\",\"tier\":\"Green\"}]}";
        var result = await Json(_creator, ImportRoute, HttpMethod.Post, new { mode = "external_override", dryRun = true, data = file });
        Assert.Equal(1, result.GetProperty("added").GetInt32());
        await Expect(_creator, "/api/votes", HttpMethod.Post, HttpStatusCode.RequestEntityTooLarge,
            new { steamId64 = Player, direction = "Positive", reason = file });
        await Expect(_creator, ImportRoute, HttpMethod.Post, HttpStatusCode.RequestEntityTooLarge,
            new { mode = "external_override", dryRun = true, data = new string(' ', 5 * 1024 * 1024) });
    }
}
