using System.Net;
using System.Text.Json;
using Tf2MvmCloudAdmin;
using Xunit;

namespace Tf2MvmCloudAdmin.Tests;

public sealed partial class CloudHttpTests
{
    private const string MembersRoute = "/api/admin/members";
    private const string ClientVoteBatchRoute = "/api/client/votes/batch";
    private const string ProfileRoute = "/api/auth/profile";
    private const string BindSteamRoute = "/api/auth/steam/start?mode=bind";
    private readonly TestSteamProfiles _steamProfiles = new();

    [Fact]
    public async Task DeletingMemberRevokesAccessAndKeepsAuditAndOverride()
    {
        var account = await Create(_creator, "deleted_owner", "Owner");
        var owner = await SignIn(account);
        await Sightings(account, Entry(Player));
        await Vote(owner, Player, "Negative", "待移除");
        await Vote(_creator, Player, "Positive", "保留");
        await Json(owner, "/api/admin/import", HttpMethod.Post,
            new { mode = "external_override", items = new[] { new { steamId64 = Player, tier = "Red" } } });

        var before = (await Meta()).Version;
        var result = await Json(_creator, $"{MembersRoute}/{account.Id}", HttpMethod.Delete);
        Assert.Equal(before + 1, result.GetProperty("version").GetInt64());
        var remaining = Assert.Single((await Snapshot()).Items);
        Assert.Equal(1, remaining.VoteCount);
        Assert.Equal(0, remaining.NegativeWeight);
        Assert.Equal(ClientTier.Red, remaining.Tier);
        await Expect(owner, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.Unauthorized);
        await Expect(_anonymous, "/api/client/me", HttpMethod.Get, HttpStatusCode.Unauthorized, token: account.Token);
        await Expect(_creator, $"{MembersRoute}/{account.Id}", HttpMethod.Delete, HttpStatusCode.NotFound);

        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT override_by IS NULL, latest_sighting_id IS NULL,
                (SELECT COUNT(*) FROM sightings WHERE account_id = $id),
                (SELECT COUNT(*) FROM audit WHERE action = '提交评价' AND actor_id IS NULL),
                (SELECT COUNT(*) FROM audit WHERE action = '删除成员' AND target = $target AND actor_id = $creator)
            FROM players_pool WHERE steam_id = $steam
            """;
        command.Parameters.AddWithValue("$id", account.Id);
        command.Parameters.AddWithValue("$target", account.Id.ToString());
        command.Parameters.AddWithValue("$creator", _creatorAccount.Id);
        command.Parameters.AddWithValue("$steam", Player);
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.True(row.GetBoolean(0));
        Assert.True(row.GetBoolean(1));
        Assert.Equal(0, row.GetInt32(2));
        Assert.Equal(1, row.GetInt32(3));
        Assert.Equal(1, row.GetInt32(4));
    }

    [Fact]
    public async Task BatchMemberDeletionRollsBackOnForbiddenUnknownAndCurrentMembers()
    {
        var ownerAccount = await Create(_creator, "deleting_owner", "Owner");
        var owner = await SignIn(ownerAccount);
        var first = await Create(_creator, "first_delete", "Evaluator");
        var second = await Create(_creator, "second_delete", "Evaluator");
        var admin = await Create(_creator, "keep_admin", "Admin");
        var evaluator = await SignIn(first);
        await Vote(evaluator, Player, "Negative", "第一票");
        await Vote(await SignIn(second), Player, "Negative", "第二票");
        var before = (await Meta()).Version;

        await Expect(evaluator, $"{MembersRoute}/{second.Id}", HttpMethod.Delete, HttpStatusCode.Forbidden);
        await Expect(owner, $"{MembersRoute}/{ownerAccount.Id}", HttpMethod.Delete, HttpStatusCode.Conflict);
        await Expect(owner, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.Forbidden,
            new { action = "delete", memberIds = new[] { first.Id, admin.Id } });
        await Expect(owner, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "delete", memberIds = new[] { first.Id, long.MaxValue } });
        await Expect(owner, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.Conflict,
            new { action = "delete", memberIds = new[] { first.Id, ownerAccount.Id } });
        Assert.Equal(before, (await Meta()).Version);
        Assert.Equal(2, Assert.Single((await Snapshot()).Items).VoteCount);
        await Expect(evaluator, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.OK);

        var result = await Json(owner, MemberBatchRoute, HttpMethod.Post,
            new { action = "delete", memberIds = new[] { first.Id, second.Id } });
        Assert.Equal(2, result.GetProperty("changed").GetInt32());
        Assert.Equal(before + 1, result.GetProperty("version").GetInt64());
        Assert.Equal(before + 1, (await Meta()).Version);
        Assert.Empty((await Snapshot()).Items);
        var members = await Json(owner, MembersRoute);
        Assert.DoesNotContain(members.EnumerateArray(), item =>
            item.GetProperty("id").GetInt64() == first.Id || item.GetProperty("id").GetInt64() == second.Id);
        var audit = await Json(owner, "/api/admin/audit");
        Assert.Single(audit.GetProperty("items").EnumerateArray(), item =>
            item.GetProperty("action").GetString() == "批量管理成员");
    }

    [Fact]
    public async Task DeletingCurrentCreatorKeepsTheLastCreatorAndRollsBackBatch()
    {
        using var last = await Send(_creator, $"{MembersRoute}/{_creatorAccount.Id}", HttpMethod.Delete, null);
        Assert.Contains("必须保留", (await Body(last, HttpStatusCode.Conflict)).GetProperty("error").GetString());
        var second = await Create(_creator, "second_creator", "Creator");
        using var batch = await Send(_creator, MemberBatchRoute, HttpMethod.Post,
            new { action = "delete", memberIds = new[] { second.Id, _creatorAccount.Id } });
        Assert.Contains("必须保留", (await Body(batch, HttpStatusCode.Conflict)).GetProperty("error").GetString());
        await SignIn(second);
        using var self = await Send(_creator, $"{MembersRoute}/{_creatorAccount.Id}", HttpMethod.Delete, null);
        Assert.Contains("不能删除当前登录账号", (await Body(self, HttpStatusCode.Conflict)).GetProperty("error").GetString());
        await Expect(_creator, $"{MembersRoute}/{second.Id}", HttpMethod.Delete, HttpStatusCode.OK);
    }

    [Fact]
    public async Task PasswordAccountCanBindSteamAndCreatorCanUnbindIt()
    {
        var account = await Create(_creator, "bind_password", "Evaluator");
        var browser = await SignIn(account);
        await Expect(_anonymous, BindSteamRoute, HttpMethod.Get, HttpStatusCode.Unauthorized);
        var flow = await BeginSteam(browser, bind: true);
        using var callback = await browser.GetAsync(flow.Callback(Player));
        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        Assert.DoesNotContain(callback.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("tf2mvm_session="));

        var profile = (await Json(browser, "/api/auth/status")).GetProperty("user");
        Assert.Equal(account.Id, profile.GetProperty("id").GetInt64());
        Assert.Equal(Player.ToString(), profile.GetProperty("steamId64").GetString());
        await Expect(browser, BindSteamRoute, HttpMethod.Get, HttpStatusCode.Conflict);
        var steamBrowser = Client();
        await CompleteSteamLogin(steamBrowser, Player);
        Assert.Equal(account.Id, (await Json(steamBrowser, "/api/auth/status")).GetProperty("user").GetProperty("id").GetInt64());
        Assert.Equal(0, _steamProfiles.Calls);

        var unbind = $"{MembersRoute}/{account.Id}/steam";
        var owner = await SignIn(await Create(_creator, "unbind_owner", "Owner"));
        await Expect(owner, unbind, HttpMethod.Delete, HttpStatusCode.Forbidden);
        await Expect(_creator, unbind, HttpMethod.Delete, HttpStatusCode.OK);
        var passwordBrowser = await SignIn(account);
        Assert.Equal(JsonValueKind.Null,
            (await Json(passwordBrowser, "/api/auth/status")).GetProperty("user").GetProperty("steamId64").ValueKind);
        var audit = (await Json(_creator, "/api/admin/audit")).GetProperty("items");
        Assert.Single(audit.EnumerateArray(), entry => entry.GetProperty("action").GetString() == "绑定Steam");
        Assert.Single(audit.EnumerateArray(), entry => entry.GetProperty("action").GetString() == "解绑Steam");
    }

    [Fact]
    public async Task SteamBindingRejectsAnotherSessionAndAnAlreadyLinkedSteamId()
    {
        var first = await Create(_creator, "binding_first", "Evaluator");
        var second = await Create(_creator, "binding_second", "Evaluator");
        var browser = await SignIn(first);
        var flow = await BeginSteam(browser, bind: true);
        await Expect(browser, "/api/auth/logout", HttpMethod.Post, HttpStatusCode.OK);
        await Expect(browser, "/api/auth/login", HttpMethod.Post, HttpStatusCode.OK,
            new { second.Username, password = Password });
        await Expect(browser, flow.Callback(Player), HttpMethod.Get, HttpStatusCode.Forbidden);
        Assert.Equal(JsonValueKind.Null,
            (await Json(browser, "/api/auth/status")).GetProperty("user").GetProperty("steamId64").ValueKind);

        var steamOnly = Client();
        await CompleteSteamLogin(steamOnly, Player);
        var steamAccount = (await Json(steamOnly, "/api/auth/status")).GetProperty("user").GetProperty("id").GetInt64();
        var conflict = await BeginSteam(browser, bind: true);
        await Expect(browser, conflict.Callback(Player), HttpMethod.Get, HttpStatusCode.Conflict);
        using var unbind = await Send(_creator, $"{MembersRoute}/{steamAccount}/steam", HttpMethod.Delete, null);
        Assert.Contains("请先为该成员设置密码", (await Body(unbind, HttpStatusCode.Conflict)).GetProperty("error").GetString());
        Assert.Equal(Player.ToString(),
            (await Json(steamOnly, "/api/auth/status")).GetProperty("user").GetProperty("steamId64").GetString());
    }

    [Fact]
    public async Task VotersCanReadMembersAndSteamIdsWithManagementLimitedToManagers()
    {
        var steamBrowser = Client();
        await CompleteSteamLogin(steamBrowser, Player);
        var evaluator = await SignIn(await Create(_creator, "list_evaluator", "Evaluator"));
        var admin = await SignIn(await Create(_creator, "list_admin", "Admin"));
        foreach (var browser in new[] { evaluator, admin })
        {
            var list = (await Json(browser, MembersRoute)).EnumerateArray().ToArray();
            Assert.All(list, member => Assert.False(member.GetProperty("canManage").GetBoolean()));
            Assert.Single(list, member => member.GetProperty("steamId64").ValueKind == JsonValueKind.String &&
                member.GetProperty("steamId64").GetString() == Player.ToString());
        }
        await Expect(steamBrowser, MembersRoute, HttpMethod.Get, HttpStatusCode.Forbidden);
        await Expect(_anonymous, MembersRoute, HttpMethod.Get, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SteamRegistrationFetchesNicknameAndProfileCanBeUpdatedWithoutVotingRole()
    {
        _steamProfiles.Nickname = "  " + new string('名', 81) + "  ";
        var browser = Client();
        await CompleteSteamLogin(browser, Player);
        var profile = (await Json(browser, "/api/auth/status")).GetProperty("user");
        Assert.Equal(new string('名', 80), profile.GetProperty("displayName").GetString());
        Assert.Empty(profile.GetProperty("roles").EnumerateArray());
        await Expect(browser, ProfileRoute, HttpMethod.Put, HttpStatusCode.Forbidden,
            new { displayName = "缺少请求头" }, csrf: false);
        await Expect(_anonymous, ProfileRoute, HttpMethod.Put, HttpStatusCode.Unauthorized, new { displayName = "未登录" });
        await Expect(browser, ProfileRoute, HttpMethod.Put, HttpStatusCode.BadRequest, new { displayName = " " });
        await Expect(browser, ProfileRoute, HttpMethod.Put, HttpStatusCode.BadRequest,
            new { displayName = "无效用户名", username = "a/b" });
        await Expect(browser, ProfileRoute, HttpMethod.Put, HttpStatusCode.Conflict,
            new { displayName = "不应保存", username = _creatorAccount.Username.ToUpperInvariant() });
        Assert.Equal(new string('名', 80),
            (await Json(browser, "/api/auth/status")).GetProperty("user").GetProperty("displayName").GetString());

        var updated = await Json(browser, ProfileRoute, HttpMethod.Put,
            new { displayName = "新的显示名", username = "new_steam_user" });
        Assert.Equal("新的显示名", updated.GetProperty("displayName").GetString());
        Assert.Equal("new_steam_user", updated.GetProperty("username").GetString());
        Assert.Equal(Player.ToString(), updated.GetProperty("steamId64").GetString());
        var displayOnly = await Json(browser, ProfileRoute, HttpMethod.Put, new { displayName = "仅改显示名" });
        Assert.Equal("new_steam_user", displayOnly.GetProperty("username").GetString());
        await CompleteSteamLogin(Client(), Player);
        Assert.Equal(1, _steamProfiles.Calls);
        _steamProfiles.Nickname = null;
        var fallback = Client();
        await CompleteSteamLogin(fallback, Other);
        Assert.Equal($"Steam_{Other}",
            (await Json(fallback, "/api/auth/status")).GetProperty("user").GetProperty("displayName").GetString());
        Assert.Equal(2, _steamProfiles.Calls);
    }

    [Fact]
    public async Task ClientVoteBatchUpsertsOnlyItsOwnVotesAndRejectsInvalidBatchesAtomically()
    {
        var account = await Create(_creator, "client_batch", "Evaluator");
        var unranked = await Create(_creator, "client_batch_unranked");
        await Vote(_creator, Player, "Positive", "保留其他成员的评价");
        var before = (await Meta()).Version;
        var first = new { items = new[] { BatchVote(Player), BatchVote(Other, "Positive", 0) } };
        await Expect(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, HttpStatusCode.Unauthorized, first);
        await ExpectNoVotingRole(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, first, unranked.Token);
        foreach (var items in new[]
        {
            new[] { BatchVote(Player), BatchVote(Player) },
            new[] { BatchVote(Player), BatchVote(SteamBase) },
            new[] { BatchVote(Player), BatchVote(Other, "Invalid") },
            new[] { BatchVote(Player), BatchVote(Other, "Positive", 30) },
            new[] { BatchVote(Player), BatchVote(Other, "Negative", 3) }
        })
        {
            await Expect(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
                new { items }, account.Token);
        }
        Assert.Equal(before, (await Meta()).Version);
        Assert.Equal(1, Assert.Single((await Snapshot()).Items).VoteCount);

        using var response = await Send(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, first, account.Token, csrf: false);
        var result = await Body(response, HttpStatusCode.OK);
        AssertExactFields(result, "submitted", "version");
        Assert.Equal(2, result.GetProperty("submitted").GetInt32());
        Assert.Equal(before + 1, result.GetProperty("version").GetInt64());
        var updated = await Json(_anonymous, ClientVoteBatchRoute, HttpMethod.Post,
            new { items = new[] { BatchVote(Player, "Positive", 0) } }, account.Token);
        Assert.Equal(before + 2, updated.GetProperty("version").GetInt64());
        var player = (await Snapshot()).Items.Single(row => row.SteamId64 == Player);
        Assert.Equal(2, player.VoteCount);
        Assert.Equal(4, player.PositiveWeight);
        Assert.Equal(0, player.NegativeWeight);
        Assert.Equal("批量玩家", player.Nickname);
    }

    [Fact]
    public async Task BatchRoutesAcceptFiveThousandItemsAndRejectLargerBatches()
    {
        var ids = Enumerable.Range(2000, 5001).Select(i => SteamBase + i).ToArray();
        var clientItems = ids.Select(id => BatchVote(id, reason: new string('a', 220))).ToArray();
        await Expect(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { items = clientItems }, _creatorAccount.Token);
        var clientResult = await Json(_anonymous, ClientVoteBatchRoute, HttpMethod.Post,
            new { items = clientItems[..5000] }, _creatorAccount.Token);
        Assert.Equal(5000, clientResult.GetProperty("submitted").GetInt32());
        Assert.Equal(1, clientResult.GetProperty("version").GetInt64());
        Assert.Equal(5000, (await Meta()).Count);
        await Expect(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, HttpStatusCode.RequestEntityTooLarge,
            new { items = new[] { BatchVote(Player, reason: new string('a', 5 * 1024 * 1024)) } }, _creatorAccount.Token);

        await Expect(_creator, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "clear_override", steamIds = ids });
        await Expect(_creator, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.OK,
            new { action = "clear_override", steamIds = ids[..5000], reason = new string('a', 1024 * 1024) });
        var account = await Create(_creator, "member_limit", "Evaluator");
        var memberIds = Enumerable.Repeat(account.Id, 5001).ToArray();
        await Expect(_creator, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "disable", memberIds });
        await Expect(_creator, MemberBatchRoute, HttpMethod.Post, HttpStatusCode.OK,
            new { action = "disable", memberIds = memberIds[..5000], padding = new string('a', 1024 * 1024) });
    }

    [Fact]
    public async Task PreventsSelfRatingAcrossAllRoutesAndRevokesPriorSelfVoteUponSteamBinding()
    {
        var account = await Create(_creator, "self_voter", "Owner");
        var owner = await SignIn(account);
        // Vote for Player BEFORE binding Steam, then bind Steam to Player -> prior self-vote must be revoked & recalculated!
        await Vote(owner, Player, "Positive", "绑定前先给自己刷好评");
        Assert.Single((await Snapshot()).Items, row => row.SteamId64 == Player && row.PositiveWeight == 3);

        var flow = await BeginSteam(owner, bind: true);
        using var callback = await owner.GetAsync(flow.Callback(Player));
        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Empty((await Snapshot()).Items);

        // Now all Web, Admin Batch, Client Single, Client Batch, and Legacy Sighting self-votes must be blocked!
        const long otherPlayer = SteamBase + 99;
        await Expect(owner, "/api/votes", HttpMethod.Post, HttpStatusCode.BadRequest,
            new { steamId64 = Player, direction = "Positive", reason = "自评" });
        await Expect(owner, PlayerBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { action = "vote", steamIds = new[] { otherPlayer, Player }, direction = "Positive", reason = "批量夹带自评" });
        await Expect(_anonymous, "/api/client/votes", HttpMethod.Post, HttpStatusCode.BadRequest,
            new { steamId64 = Player, direction = "Positive", reason = "客户端自评" }, account.Token);
        await Expect(_anonymous, ClientVoteBatchRoute, HttpMethod.Post, HttpStatusCode.BadRequest,
            new { items = new[] { BatchVote(otherPlayer, "Positive", 0), BatchVote(Player, "Positive", 0) } }, account.Token);

        var sightingRes = await Json(_anonymous, "/api/client/sightings", HttpMethod.Post,
            new { reporterSteamId64 = otherPlayer, entries = new[] { Entry(Player, "Green", "伪造他人上报自己") } }, account.Token);
        Assert.Equal(0, sightingRes.GetProperty("accepted").GetInt32());
        Assert.Empty((await Snapshot()).Items);
    }

    private static object BatchVote(long steamId, string direction = "Negative", int days = 30, string reason = "批量评价") =>
        new { steamId64 = steamId.ToString(), nickname = "批量玩家", direction, reason, expiresInDays = days };

    private sealed class TestSteamProfiles : ISteamProfileFetcher
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string? Nickname { get; set; }

        public Task<string?> FetchNicknameAsync(long steamId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Nickname);
        }
    }
}
