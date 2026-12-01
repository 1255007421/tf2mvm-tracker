using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Tf2MvmCloudAdmin.Tests;

public sealed partial class CloudHttpTests
{
    private const string SteamEndpoint = "https://steamcommunity.com/openid/login";
    private const string RequiredSigned = "op_endpoint,return_to,response_nonce,assoc_handle,claimed_id,identity";
    private const string NoVotingRole = "当前账号尚未获得评价身份，请联系管理员授衔";
    private readonly TestSteamVerifier _steamVerifier = new();

    [Fact]
    public async Task SteamLoginRegistersOnceAndPasswordLoginRejectsTheAccount()
    {
        var browser = Client();
        await CompleteSteamLogin(browser, Player);
        var first = (await Json(browser, "/api/auth/status")).GetProperty("user");
        var id = first.GetProperty("id").GetInt64();
        Assert.Equal($"steam_{Player}", first.GetProperty("username").GetString());
        Assert.Equal($"Steam_{Player}", first.GetProperty("displayName").GetString());
        Assert.Empty(first.GetProperty("roles").EnumerateArray());
        using (var connection = OpenDatabase())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT initial_token_pending FROM accounts WHERE steam_id = $steam";
            command.Parameters.AddWithValue("$steam", Player);
            Assert.Equal(1L, command.ExecuteScalar());
        }

        var secondBrowser = Client();
        await CompleteSteamLogin(secondBrowser, Player);
        var second = (await Json(secondBrowser, "/api/auth/status")).GetProperty("user");
        Assert.Equal(id, second.GetProperty("id").GetInt64());
        var logs = (await Json(_creator, "/api/admin/audit")).GetProperty("items");
        Assert.Single(logs.EnumerateArray(), item => item.GetProperty("action").GetString() == "Steam注册");
        using var password = await Send(_anonymous, "/api/auth/login", HttpMethod.Post, new { username = $"steam_{Player}", password = "" });
        Assert.Equal("该账号未设置密码，请使用 Steam 登录。",
            (await Body(password, HttpStatusCode.Unauthorized)).GetProperty("error").GetString());
        Assert.Equal(2, _steamVerifier.Calls);
    }

    [Fact]
    public async Task SteamCallbackRejectsForgedSignaturesAndNonSteamIdentities()
    {
        var forged = await BeginSteam(_anonymous);
        await Expect(_anonymous, forged.Callback(Player, signature: "invalid"), HttpMethod.Get, HttpStatusCode.Unauthorized);
        Assert.Equal(1, _steamVerifier.Calls);
        var invalidIdentity = await BeginSteam(_anonymous);
        await Expect(_anonymous, invalidIdentity.Callback(SteamBase), HttpMethod.Get, HttpStatusCode.BadRequest);
        Assert.Equal(2, _steamVerifier.Calls);
        Assert.Equal(JsonValueKind.Null, (await Json(_anonymous, "/api/auth/status")).GetProperty("user").ValueKind);
    }

    [Fact]
    public async Task SteamCallbackConsumesStateOnceAcrossConcurrentRequestsAndRejectsExpiredState()
    {
        var flow = await BeginSteam(_anonymous);
        var attempts = await Task.WhenAll(
            CallbackWithCookie(Client(), flow, Player),
            CallbackWithCookie(Client(), flow, Player));
        Assert.Single(attempts, status => status == HttpStatusCode.Found);
        Assert.Single(attempts, status => status == HttpStatusCode.BadRequest);
        Assert.Equal(1, _steamVerifier.Calls);

        var expired = await BeginSteam(_anonymous);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.BadRequest, await CallbackWithCookie(Client(), expired, Other));
        Assert.Equal(1, _steamVerifier.Calls);
    }

    [Fact]
    public async Task SteamCallbackRequiresBoundBrowserAndExactSignedReturnUrl()
    {
        var flow = await BeginSteam(_anonymous);
        await Expect(Client(), flow.Callback(Player), HttpMethod.Get, HttpStatusCode.BadRequest);
        await Expect(_anonymous, flow.Callback(Player, returnTo: flow.ReturnTo.AbsoluteUri + "&extra=1"),
            HttpMethod.Get, HttpStatusCode.BadRequest);
        await Expect(_anonymous, flow.Callback(Player, signed: "op_endpoint,return_to,response_nonce,assoc_handle"),
            HttpMethod.Get, HttpStatusCode.BadRequest);
        await Expect(_anonymous, flow.Callback(Player) + "&nonce=" + flow.Nonce, HttpMethod.Get, HttpStatusCode.BadRequest);
        Assert.Equal(0, _steamVerifier.Calls);
        using var success = await _anonymous.GetAsync(flow.Callback(Player));
        Assert.Equal(HttpStatusCode.Found, success.StatusCode);
    }

    [Fact]
    public async Task SteamStartRejectsUnconfiguredExternalHostAndUsesConfiguredOrigin()
    {
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/steam/start"))
        {
            request.Headers.Host = "example.invalid";
            using var response = await _anonymous.SendAsync(request);
            Assert.Contains("仅允许本机环回地址",
                (await Body(response, HttpStatusCode.BadRequest)).GetProperty("error").GetString());
        }
        // Simulate a reverse proxy that preserves the host and forwards the original scheme.
        await _app.DisposeAsync();
        _app = StartApp("--PublicBaseUrl", "https://tf2.example.test:8443");
        await _app.StartAsync();
        var browser = Client();
        await Expect(browser, "/api/auth/steam/start", HttpMethod.Get, HttpStatusCode.BadRequest);

        using var start = new HttpRequestMessage(HttpMethod.Get, "/api/auth/steam/start");
        start.Headers.Host = "tf2.example.test:8443";
        start.Headers.Add("X-Forwarded-Proto", "https");
        using var redirect = await browser.SendAsync(start);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        var flow = ReadFlow(redirect);
        Assert.Equal("https://tf2.example.test:8443", flow.ReturnTo.GetLeftPart(UriPartial.Authority));
        Assert.StartsWith("__Host-", flow.Cookie);
        using (var wrongPort = new HttpRequestMessage(HttpMethod.Get, flow.Callback(Player)))
        {
            wrongPort.Headers.Host = "tf2.example.test:8444";
            wrongPort.Headers.Add("X-Forwarded-Proto", "https");
            wrongPort.Headers.Add("Cookie", flow.Cookie);
            using var rejected = await browser.SendAsync(wrongPort);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(0, _steamVerifier.Calls);
        }
        using var callback = new HttpRequestMessage(HttpMethod.Get, flow.Callback(Player));
        callback.Headers.Host = "tf2.example.test:8443";
        callback.Headers.Add("X-Forwarded-Proto", "https");
        callback.Headers.Add("Cookie", flow.Cookie);
        using var result = await browser.SendAsync(callback);
        Assert.Equal(HttpStatusCode.Found, result.StatusCode);
        Assert.Contains(result.Headers.GetValues("Set-Cookie"),
            cookie => cookie.StartsWith("tf2mvm_session=") && cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SteamLoginRejectsDisabledAccount()
    {
        var browser = Client();
        await CompleteSteamLogin(browser, Player);
        var id = (await Json(browser, "/api/auth/status")).GetProperty("user").GetProperty("id").GetInt64();
        await Expect(_creator, $"/api/admin/members/{id}/disabled", HttpMethod.Put, HttpStatusCode.OK, new { isDisabled = true });
        var later = Client();
        var flow = await BeginSteam(later);
        await Expect(later, flow.Callback(Player), HttpMethod.Get, HttpStatusCode.Forbidden);
        Assert.Equal(JsonValueKind.Null, (await Json(later, "/api/auth/status")).GetProperty("user").ValueKind);
    }

    [Fact]
    public async Task SteamMemberCanReadAndRotateTokenButCannotSubmitOrRevokeRatings()
    {
        var browser = Client();
        await CompleteSteamLogin(browser, Reporter);
        var token = (await Json(browser, "/api/auth/token", HttpMethod.Post)).GetProperty("apiToken").GetString();
        await Expect(_creator, "/api/admin/settings", HttpMethod.Put, HttpStatusCode.OK, new { requireTokenForSync = true });
        await Expect(_anonymous, "/api/client/me", HttpMethod.Get, HttpStatusCode.Unauthorized);
        var me = await Json(_anonymous, "/api/client/me", token: token);
        AssertExactFields(me, "id", "username", "displayName", "steamId64", "roles", "canVote");
        Assert.Equal(Reporter, me.GetProperty("steamId64").GetInt64());
        Assert.Empty(me.GetProperty("roles").EnumerateArray());
        Assert.False(me.GetProperty("canVote").GetBoolean());
        foreach (var route in new[] { "/api/tiers/meta", "/api/tiers/snapshot" })
            await Expect(_anonymous, route, HttpMethod.Get, HttpStatusCode.OK, token: token);
        await Vote(_creator, Player, "Positive", "readable");
        await Expect(browser, "/api/players/overview", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(browser, $"/api/players/{Player}", HttpMethod.Get, HttpStatusCode.OK);

        var vote = new { steamId64 = Player, direction = "Negative" };
        await ExpectNoVotingRole(browser, "/api/votes", HttpMethod.Post, vote);
        await ExpectNoVotingRole(browser, $"/api/votes/{Player}", HttpMethod.Delete);
        await ExpectNoVotingRole(browser, $"/api/players/{Player}/pinned-reason", HttpMethod.Put, new { reason = "blocked" });
        await ExpectNoVotingRole(_anonymous, "/api/client/votes", HttpMethod.Post, vote, token);
        await ExpectNoVotingRole(_anonymous, $"/api/client/votes/{Player}", HttpMethod.Delete, token: token);
        await ExpectNoVotingRole(_anonymous, "/api/client/sightings", HttpMethod.Post,
            new { reporterSteamId64 = Reporter, entries = new[] { Entry(Player) } }, token);
    }

    [Fact]
    public async Task EmptyRolesDemoteMemberAndExcludeExistingBallotWithoutRemovingLastCreator()
    {
        var member = await Create(_creator, "evaluator", "Evaluator");
        var browser = await SignIn(member);
        await Vote(browser, Player, "Positive", "评级");
        Assert.Single((await Snapshot()).Items);

        var demotion = new { displayName = "evaluator", roles = Array.Empty<string>() };
        await Expect(_creator, $"/api/admin/members/{member.Id}", HttpMethod.Put, HttpStatusCode.OK, demotion);
        Assert.Empty((await Snapshot()).Items);
        await ExpectNoVotingRole(browser, $"/api/votes/{Player}", HttpMethod.Delete);
        var overview = await Json(browser, $"/api/players/{Player}");
        Assert.Single(overview.GetProperty("votes").GetProperty("items").EnumerateArray());
        await Expect(_creator, $"/api/admin/members/{_creatorAccount.Id}", HttpMethod.Put, HttpStatusCode.Conflict, demotion);
    }

    [Fact]
    public async Task OwnerCanGrantDemoteDisableAndReenableNewSteamMember()
    {
        var owner = await SignIn(await Create(_creator, "owner", "Owner"));
        var browser = Client();
        await CompleteSteamLogin(browser, Player);
        var profile = (await Json(browser, "/api/auth/status")).GetProperty("user");
        var id = profile.GetProperty("id").GetInt64();
        var displayName = profile.GetProperty("displayName").GetString();
        var memberRoute = $"/api/admin/members/{id}";

        await Expect(owner, memberRoute, HttpMethod.Put, HttpStatusCode.OK, new { displayName, roles = new[] { "Evaluator" } });
        var granted = (await Json(browser, "/api/auth/status")).GetProperty("user");
        Assert.Equal("Evaluator", Assert.Single(granted.GetProperty("roles").EnumerateArray()).GetString());
        await Expect(owner, memberRoute, HttpMethod.Put, HttpStatusCode.OK, new { displayName, roles = Array.Empty<string>() });
        var demoted = (await Json(browser, "/api/auth/status")).GetProperty("user");
        Assert.Empty(demoted.GetProperty("roles").EnumerateArray());

        await Expect(owner, memberRoute + "/disabled", HttpMethod.Put, HttpStatusCode.OK, new { isDisabled = true });
        Assert.Equal(JsonValueKind.Null, (await Json(browser, "/api/auth/status")).GetProperty("user").ValueKind);
        var flow = await BeginSteam(browser);
        await Expect(browser, flow.Callback(Player), HttpMethod.Get, HttpStatusCode.Forbidden);

        await Expect(owner, memberRoute + "/disabled", HttpMethod.Put, HttpStatusCode.OK, new { isDisabled = false });
        await CompleteSteamLogin(browser, Player);
        var enabled = (await Json(browser, "/api/auth/status")).GetProperty("user");
        Assert.Equal(id, enabled.GetProperty("id").GetInt64());
        Assert.Empty(enabled.GetProperty("roles").EnumerateArray());
    }

    [Fact]
    public async Task WebAndClientCanVoteWithoutSightingsAndRevokeOnlyTheirOwnVote()
    {
        await Json(_creator, "/api/votes", HttpMethod.Post, new
        {
            steamId64 = Player.ToString(), direction = "Negative", nickname = "直评玩家", reason = "Web 评价"
        });
        var member = await Create(_creator, "evaluator", "Evaluator");
        await Json(_anonymous, "/api/client/votes", HttpMethod.Post, new
        {
            steamId64 = Player, direction = "Negative", map = "cp_dustbowl", mission = "notes only", expiresInDays = 30
        }, member.Token);
        await Json(_anonymous, "/api/client/votes", HttpMethod.Post, new { steamId64 = Other, direction = "Positive" }, member.Token);
        var snapshot = await Snapshot();
        Assert.Equal("直评玩家", snapshot.Items.Single(item => item.SteamId64 == Player).Nickname);
        Assert.Equal(Other.ToString(), snapshot.Items.Single(item => item.SteamId64 == Other).Nickname);
        var candidates = (await Json(_creator, "/api/players/candidates?q=直评"))
            .GetProperty("items").EnumerateArray();
        Assert.Equal(JsonValueKind.Null, Assert.Single(candidates).GetProperty("seenAt").ValueKind);
        var overview = (await Json(_creator, "/api/players/overview?q=直评"))
            .GetProperty("players").GetProperty("items").EnumerateArray();
        Assert.Equal(Player.ToString(), Assert.Single(overview).GetProperty("steamId64").GetString());

        var detail = await Json(_creator, $"/api/players/{Player}");
        Assert.Equal(0, detail.GetProperty("sightings").GetProperty("total").GetInt32());
        Assert.Equal(1, detail.GetProperty("player").GetProperty("distinctNegativeMatches").GetInt32());
        var clientVote = detail.GetProperty("votes").GetProperty("items").EnumerateArray()
            .Single(vote => vote.GetProperty("accountId").GetInt64() == member.Id);
        Assert.Equal(JsonValueKind.Null, clientVote.GetProperty("sightingId").ValueKind);
        Assert.Equal("cp_dustbowl", clientVote.GetProperty("map").GetString());
        Assert.Equal("notes only", clientVote.GetProperty("mission").GetString());

        await Expect(_anonymous, $"/api/client/votes/{Player}", HttpMethod.Delete, HttpStatusCode.OK, token: member.Token);
        Assert.Equal(1, (await Snapshot()).Items.Single(item => item.SteamId64 == Player).VoteCount);
        await Expect(_creator, $"/api/votes/{Player}", HttpMethod.Delete, HttpStatusCode.OK);
        Assert.DoesNotContain((await Snapshot()).Items, item => item.SteamId64 == Player);
    }

    [Fact]
    public async Task TierOverrideTakesPrecedenceAndPreservesTheUnderlyingVoteStatistics()
    {
        await Vote(_creator, Player, "Negative", "原评价");
        using (var connection = OpenDatabase())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE players_pool SET override_tier = 'Reliable', override_reason = '导入原因' WHERE steam_id = $steam";
            command.Parameters.AddWithValue("$steam", Player);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await Expect(_creator, $"/api/players/{Player}/pinned-reason", HttpMethod.Put, HttpStatusCode.OK, new { reason = "置顶原因" });
        var rated = Assert.Single((await Snapshot()).Items);
        Assert.Equal(ClientTier.Reliable, rated.Tier);
        Assert.Equal("导入原因", rated.Reason);
        Assert.Equal(3, rated.NegativeWeight);
        Assert.Equal(1, rated.VoteCount);

        await Expect(_creator, $"/api/votes/{Player}", HttpMethod.Delete, HttpStatusCode.OK);
        await Expect(_creator, "/api/admin/weights", HttpMethod.Put, HttpStatusCode.OK, WeightBody(8));
        var retained = Assert.Single((await Snapshot()).Items);
        Assert.Equal(ClientTier.Reliable, retained.Tier);
        Assert.Equal("导入原因", retained.Reason);
        Assert.Equal(0, retained.NegativeWeight);
        Assert.Equal(0, retained.VoteCount);
    }

    [Fact]
    public async Task TierOverrideWithoutReasonUsesVoteReasonOrPinnedReason()
    {
        await Vote(_creator, Player, "Negative", "旧评价原因");
        using (var connection = OpenDatabase())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE players_pool SET override_tier = 'Reliable', override_reason = '' WHERE steam_id = $steam";
            command.Parameters.AddWithValue("$steam", Player);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await Vote(_creator, Player, "Negative", "现有评价原因");
        var voted = Assert.Single((await Snapshot()).Items);
        Assert.Equal(ClientTier.Reliable, voted.Tier);
        Assert.Equal("现有评价原因", voted.Reason);

        await Expect(_creator, $"/api/players/{Player}/pinned-reason", HttpMethod.Put, HttpStatusCode.OK, new { reason = "置顶原因" });
        await Expect(_creator, $"/api/votes/{Player}", HttpMethod.Delete, HttpStatusCode.OK);
        var retained = Assert.Single((await Snapshot()).Items);
        Assert.Equal(ClientTier.Reliable, retained.Tier);
        Assert.Equal("置顶原因", retained.Reason);
        Assert.Equal(0, retained.VoteCount);
    }

    [Fact]
    public async Task LegacyDatabaseUpgradePreservesBallotsAggregatesAndForeignKeysAcrossRestarts()
    {
        await Sightings(_creatorAccount, Entry(Player, "Red"), Entry(Other));
        await Expect(_creator, $"/api/players/{Player}/pinned-reason", HttpMethod.Put, HttpStatusCode.OK, new { reason = "旧库置顶" });
        var before = await Snapshot();
        await _app.DisposeAsync();
        using (var connection = OpenDatabase(foreignKeys: false))
        using (var command = connection.CreateCommand())
        {
            // Restore the v2.0.0 schema around the populated rows, including both foreign key dependents.
            command.CommandText = """
                BEGIN IMMEDIATE;
                CREATE TABLE legacy_pool (
                    steam_id INTEGER PRIMARY KEY,
                    latest_sighting_id INTEGER NOT NULL REFERENCES sightings(id),
                    pinned_reason TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO legacy_pool SELECT steam_id, latest_sighting_id, pinned_reason FROM players_pool;
                DROP TABLE players_pool;
                ALTER TABLE legacy_pool RENAME TO players_pool;
                DROP INDEX accounts_steam_id;
                ALTER TABLE accounts DROP COLUMN steam_id;
                ALTER TABLE votes DROP COLUMN map;
                ALTER TABLE votes DROP COLUMN mission;
                DROP TABLE openid_states;
                COMMIT;
                """;
            command.ExecuteNonQuery();
        }

        for (var restart = 0; restart < 2; restart++)
        {
            if (restart > 0)
                await _app.DisposeAsync();
            _app = StartApp();
            await _app.StartAsync();
            _anonymous = Client();
            var after = await Snapshot();
            Assert.Equal(before.Version, after.Version);
            Assert.Equal(before.UpdatedAt, after.UpdatedAt);
            Assert.Equal(Assert.Single(before.Items), Assert.Single(after.Items));
            using var connection = OpenDatabase();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT p.nickname, p.pinned_reason, p.updated_at = s.seen_at, v.sighting_id = s.id
                FROM players_pool p JOIN sightings s ON s.id = p.latest_sighting_id
                JOIN votes v ON v.steam_id = p.steam_id
                WHERE p.steam_id = $steam
                """;
            command.Parameters.AddWithValue("$steam", Player);
            using (var row = command.ExecuteReader())
            {
                Assert.True(row.Read());
                Assert.Equal("Player101", row.GetString(0));
                Assert.Equal("旧库置顶", row.GetString(1));
                Assert.True(row.GetBoolean(2));
                Assert.True(row.GetBoolean(3));
                Assert.False(row.Read());
            }
            command.CommandText = "PRAGMA foreign_key_check";
            Assert.Null(command.ExecuteScalar());
            command.CommandText = "DELETE FROM players_pool WHERE steam_id = $steam";
            Assert.Equal(19, Assert.Throws<SqliteException>(() => command.ExecuteNonQuery()).SqliteErrorCode);
        }

        using var migrated = OpenDatabase();
        using var delete = migrated.CreateCommand();
        delete.CommandText = "DELETE FROM sightings WHERE steam_id = $other";
        delete.Parameters.AddWithValue("$other", Other);
        Assert.Equal(1, delete.ExecuteNonQuery());
        delete.CommandText = "SELECT latest_sighting_id FROM players_pool WHERE steam_id = $other";
        Assert.Equal(DBNull.Value, delete.ExecuteScalar());
    }

    private static async Task ExpectNoVotingRole(HttpClient client, string route, HttpMethod method,
        object? body = null, string? token = null)
    {
        using var response = await Send(client, route, method, body, token);
        Assert.Equal(NoVotingRole, (await Body(response, HttpStatusCode.Forbidden)).GetProperty("error").GetString());
    }

    private static async Task<SteamFlow> BeginSteam(HttpClient browser, bool bind = false)
    {
        using var redirect = await browser.GetAsync(bind ? "/api/auth/steam/start?mode=bind" : "/api/auth/steam/start");
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        return ReadFlow(redirect);
    }

    private static SteamFlow ReadFlow(HttpResponseMessage redirect)
    {
        var location = redirect.Headers.Location!;
        Assert.Equal(SteamEndpoint, location.GetLeftPart(UriPartial.Path));
        var fields = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("checkid_setup", fields["openid.mode"].ToString());
        var returnTo = new Uri(fields["openid.return_to"].ToString());
        var nonce = QueryHelpers.ParseQuery(returnTo.Query)["nonce"].ToString();
        var cookie = Assert.Single(redirect.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max-age=600", cookie, StringComparison.OrdinalIgnoreCase);
        return new SteamFlow(returnTo, nonce, cookie.Split(';', 2)[0]);
    }

    private static async Task CompleteSteamLogin(HttpClient browser, long steamId)
    {
        var flow = await BeginSteam(browser);
        using var callback = await browser.GetAsync(flow.Callback(steamId));
        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
    }

    private static async Task<HttpStatusCode> CallbackWithCookie(HttpClient client, SteamFlow flow, long steamId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, flow.Callback(steamId));
        request.Headers.Add("Cookie", flow.Cookie);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private SqliteConnection OpenDatabase(bool foreignKeys = true)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFile, ForeignKeys = foreignKeys, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private sealed record SteamFlow(Uri ReturnTo, string Nonce, string Cookie)
    {
        public string Callback(long steamId, string signature = "valid", string? returnTo = null, string signed = RequiredSigned)
        {
            var identity = $"https://steamcommunity.com/openid/id/{steamId}";
            return QueryHelpers.AddQueryString(ReturnTo.PathAndQuery, new Dictionary<string, string?>
            {
                ["openid.ns"] = "http://specs.openid.net/auth/2.0",
                ["openid.mode"] = "id_res",
                ["openid.op_endpoint"] = SteamEndpoint,
                ["openid.return_to"] = returnTo ?? ReturnTo.AbsoluteUri,
                ["openid.claimed_id"] = identity,
                ["openid.identity"] = identity,
                ["openid.response_nonce"] = "fixture-nonce",
                ["openid.assoc_handle"] = "fixture-handle",
                ["openid.signed"] = signed,
                ["openid.sig"] = signature
            });
        }
    }

    private sealed class TestSteamVerifier : ISteamOpenIdVerifier
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<bool> VerifyAsync(IReadOnlyDictionary<string, string> assertion, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(assertion["openid.sig"] == "valid");
        }
    }
}
