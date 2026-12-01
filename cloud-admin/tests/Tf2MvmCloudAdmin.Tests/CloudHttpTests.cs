using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Tf2MvmCloudAdmin;
using Xunit;

namespace Tf2MvmCloudAdmin.Tests;

public sealed partial class CloudHttpTests : IAsyncLifetime
{
    private const long SteamBase = 76561197960265728;
    private const long Reporter = SteamBase + 100;
    private const long Player = SteamBase + 101;
    private const long Other = SteamBase + 102;
    private const string Password = "Offline-test-123!";
    private const string NewPassword = "Offline-test-456!";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tf2mvm-http-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private readonly List<HttpClient> _clients = [];
    private WebApplication _app = null!;
    private HttpClient _creator = null!;
    private HttpClient _anonymous = null!;
    private Member _creatorAccount = null!;

    public async Task InitializeAsync()
    {
        _app = StartApp();
        await _app.StartAsync();
        _anonymous = Client();
        _creator = Client();
        var start = await Json(_anonymous, "/api/auth/status");
        Assert.True(start.GetProperty("setupRequired").GetBoolean());
        using var response = await Send(_creator, "/api/auth/setup", HttpMethod.Post, new
        {
            username = "creator", displayName = "制作者测试", password = Password
        });
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        var setup = await Body(response, HttpStatusCode.OK);
        _creatorAccount = new Member(setup.GetProperty("user").GetProperty("id").GetInt64(),
            "creator", setup.GetProperty("apiToken").GetString()!);
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients)
            client.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFile, ForeignKeys = true, DefaultTimeout = 10
        }.ToString());
        SqliteConnection.ClearPool(pool);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task LegacySightingUploadsValidateEntriesAndAutoVotingIsIdempotent()
    {
        await Expect(_anonymous, "/api/client/sightings", HttpMethod.Post, HttpStatusCode.Unauthorized,
            new { reporterSteamId64 = Reporter, entries = new[] { Entry(Player) } });
        await Expect(_anonymous, "/api/client/sightings", HttpMethod.Post, HttpStatusCode.BadRequest,
            new { reporterSteamId64 = SteamBase, entries = new[] { Entry(Player) } }, token: _creatorAccount.Token);

        var payload = new[] { Entry(Reporter), Entry(Other, map: "cp_dustbowl"), Entry(SteamBase), Entry(Player, "Red") };
        var result = await Sightings(_creatorAccount, payload);
        Assert.Equal(1, result.GetProperty("accepted").GetInt32());
        Assert.Equal(3, result.GetProperty("skipped").GetInt32());
        var meta = await Meta();
        Assert.Equal(1, meta.Version);
        var tier = Assert.Single((await Snapshot()).Items);
        Assert.Equal(ClientTier.Yellow, tier.Tier);
        Assert.Equal(3, tier.NegativeWeight);
        Assert.Equal(1, tier.VoteCount);
        Assert.Equal(Player, tier.SteamId64);
        Assert.Equal("测试原因", tier.Reason);
        await Sightings(_creatorAccount, payload);
        Assert.Equal(meta.Version, (await Meta()).Version);

        var list = await Json(_creator, "/api/players/candidates?mine=true&q=player&map=BigRock&mission=broken");
        var candidate = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(Player.ToString(), candidate.GetProperty("steamId64").GetString());
        Assert.Equal("制作者测试", candidate.GetProperty("reporter").GetString());
        await Vote(_creator, Player, "Positive", "人工更新");
        Assert.Equal(ClientTier.Green, Assert.Single((await Snapshot()).Items).Tier);
        await Expect(_creator, "/api/votes/" + Player, HttpMethod.Delete, HttpStatusCode.OK);
        Assert.Empty((await Snapshot()).Items);
        await Sightings(_creatorAccount, payload);
        Assert.Empty((await Snapshot()).Items);

        await Sightings(_creatorAccount, Entry(Player, "Green", reason: "客户端更新"));
        var updated = Assert.Single((await Snapshot()).Items);
        Assert.Equal("客户端更新", updated.Reason);
        Assert.Equal(3, updated.PositiveWeight);
    }

    [Fact]
    public async Task SightingLimitAndNoAutomaticVoteWithoutSupportedLocalTier()
    {
        var entries = Enumerable.Range(0, 202).Select(index =>
            Entry(SteamBase + 1000 + index, index == 0 ? "Reliable" : null)).ToArray();
        var result = await Sightings(_creatorAccount, entries);
        Assert.Equal(200, result.GetProperty("accepted").GetInt32());
        Assert.Equal(2, result.GetProperty("skipped").GetInt32());
        Assert.Empty((await Snapshot()).Items);
        var list = await Json(_creator, "/api/players/candidates?page=2");
        Assert.Equal(200, list.GetProperty("total").GetInt32());
        Assert.Equal(2, list.GetProperty("page").GetInt32());
        Assert.Equal(40, list.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task WeightSettingsAndOwnerDelegationEnforcePermissions()
    {
        var owner = await Create(_creator, "owner", "Owner");
        var admin = await Create(_creator, "admin", "Admin");
        var combo = await Create(_creator, "combo", "Evaluator", "Admin");
        var ownerClient = await SignIn(owner);
        var adminClient = await SignIn(admin);
        var evaluator = await Create(ownerClient, "lower", "Evaluator");
        var evaluatorClient = await SignIn(evaluator);

        foreach (var client in new[] { ownerClient, adminClient, evaluatorClient })
        {
            await Expect(client, "/api/admin/weights/preview", HttpMethod.Post, HttpStatusCode.Forbidden, WeightBody());
            await Expect(client, "/api/admin/weights", HttpMethod.Put, HttpStatusCode.Forbidden, WeightBody());
            await Expect(client, "/api/admin/settings", HttpMethod.Put, HttpStatusCode.Forbidden, new { requireTokenForSync = true });
        }
        foreach (var role in new[] { "Creator", "Owner", "Admin" })
        {
            await Expect(ownerClient, "/api/admin/members", HttpMethod.Post, HttpStatusCode.Forbidden,
                new { username = "bad", displayName = "Bad", password = Password, roles = new[] { role } });
            await Expect(ownerClient, "/api/admin/members/" + evaluator.Id, HttpMethod.Put, HttpStatusCode.Forbidden,
                new { displayName = "Escalated", roles = new[] { "Evaluator", role } });
        }
        foreach (var target in new[] { _creatorAccount, admin, owner, combo })
        {
            var path = "/api/admin/members/" + target.Id;
            await Expect(ownerClient, path, HttpMethod.Put, HttpStatusCode.Forbidden,
                new { displayName = "Demoted", roles = Array.Empty<string>() });
            await Expect(ownerClient, path + "/disabled", HttpMethod.Put, HttpStatusCode.Forbidden, new { isDisabled = true });
            await Expect(ownerClient, path + "/password", HttpMethod.Post, HttpStatusCode.Forbidden, new { password = NewPassword });
            await Expect(ownerClient, path + "/token", HttpMethod.Post, HttpStatusCode.Forbidden);
        }
        await Expect(ownerClient, "/api/admin/members/" + evaluator.Id + "/password", HttpMethod.Post,
            HttpStatusCode.OK, new { password = NewPassword });
        await Expect(evaluatorClient, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.Unauthorized);
        await Expect(ownerClient, "/api/admin/audit", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(adminClient, "/api/admin/audit", HttpMethod.Get, HttpStatusCode.Forbidden);
        await Expect(_creator, "/api/admin/members/" + _creatorAccount.Id + "/disabled", HttpMethod.Put,
            HttpStatusCode.Conflict, new { isDisabled = true });
        await Expect(_creator, "/api/admin/members/" + _creatorAccount.Id, HttpMethod.Put,
            HttpStatusCode.Conflict, new { displayName = "Creator", roles = new[] { "Admin" } });
    }

    [Fact]
    public async Task FuseRevokesTokenAndSessionAndReenableRestoresOnlyCurrentVotes()
    {
        var member = await Create(_creator, "combo", "Admin", "Evaluator");
        var memberClient = await SignIn(member);
        await Sightings(member, Entry(Player, "Orange"), Entry(Other));
        await Vote(memberClient, Other, "Negative", "观察期", 30);
        var before = (await Meta()).Version;
        Assert.Equal(2, (await Snapshot()).Items.Count);
        Assert.Equal(2, (await Snapshot()).Items[0].NegativeWeight);
        var route = "/api/admin/members/" + member.Id + "/disabled";
        await Expect(_creator, route, HttpMethod.Put, HttpStatusCode.OK, new { isDisabled = true });
        Assert.Equal(before + 1, (await Meta()).Version);
        Assert.Empty((await Snapshot()).Items);
        await Expect(memberClient, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.Unauthorized);
        await Expect(_anonymous, "/api/client/sightings", HttpMethod.Post, HttpStatusCode.Unauthorized,
            new { reporterSteamId64 = Reporter, entries = new[] { Entry(Player) } }, token: member.Token);

        _clock.Advance(TimeSpan.FromDays(31));
        var currentCreator = await SignIn(_creatorAccount);
        await Expect(currentCreator, route, HttpMethod.Put, HttpStatusCode.OK, new { isDisabled = false });
        Assert.Equal(Player, Assert.Single((await Snapshot()).Items).SteamId64);
        var restored = await SignIn(member);
        await Expect(restored, "/api/players/candidates", HttpMethod.Get, HttpStatusCode.OK);
        var token = (await Json(restored, "/api/auth/token", HttpMethod.Post)).GetProperty("apiToken").GetString();
        Assert.NotEqual(member.Token, token);
        await Expect(_anonymous, "/api/client/sightings", HttpMethod.Post, HttpStatusCode.OK,
            new { reporterSteamId64 = Reporter, entries = new[] { Entry(Player) } }, token: token);
        var audit = await Json(currentCreator, "/api/admin/audit");
        Assert.Contains("熔断成员", audit.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task MetaAndSnapshotProcessExpirationsOnceAtTheBoundary()
    {
        await Sightings(_creatorAccount, Entry(Player), Entry(Other));
        await Vote(_creator, Player, "Negative", "观察 A", 30);
        await Vote(_creator, Other, "Negative", "观察 B", 90);
        var initial = await Meta();
        Assert.Equal(2, initial.Count);
        _clock.Advance(TimeSpan.FromDays(30));
        var afterMeta = await Meta();
        Assert.Equal(initial.Version + 1, afterMeta.Version);
        Assert.Equal(1, afterMeta.Count);
        Assert.Equal(Other, Assert.Single((await Snapshot()).Items).SteamId64);
        Assert.Equal(afterMeta.Version, (await Meta()).Version);
        _clock.Advance(TimeSpan.FromDays(60));
        var snapshot = await Snapshot();
        Assert.Equal(afterMeta.Version + 1, snapshot.Version);
        Assert.Empty(snapshot.Items);
        Assert.Equal(snapshot.Version, (await Meta()).Version);
    }

    [Fact]
    public async Task SameMatchAndCrossMatchAreShownInOverviewAndDetails()
    {
        var owner = await Create(_creator, "owner", "Owner");
        var seen = new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);
        await Sightings(_creatorAccount, Entry(Player, "Red", seen: seen), Entry(Other, "Red", seen: seen));
        await Sightings(owner,
            Entry(Player, "Red", map: "MVM_BIGROCK", server: "mvm server", seen: seen.AddHours(2)),
            Entry(Other, "Red", seen: seen.AddHours(4)));
        var overview = await Json(_creator, "/api/players/overview?concentrated=true");
        Assert.Equal(1, overview.GetProperty("concentratedCount").GetInt32());
        var item = Assert.Single(overview.GetProperty("players").GetProperty("items").EnumerateArray());
        Assert.Equal(Player.ToString(), item.GetProperty("steamId64").GetString());
        Assert.True(item.GetProperty("concentratedSingleMatch").GetBoolean());
        var detail = await Json(_creator, "/api/players/" + Other);
        var other = detail.GetProperty("player");
        Assert.False(other.GetProperty("concentratedSingleMatch").GetBoolean());
        Assert.Equal(2, other.GetProperty("distinctNegativeMatches").GetInt32());
        Assert.Equal(2, detail.GetProperty("sightings").GetProperty("total").GetInt32());
        Assert.Equal(2, detail.GetProperty("votes").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task PublicSnapshotMatchesClientContractAndExcludesBallotDetails()
    {
        var owner = await Create(_creator, "owner", "Owner");
        var admin = await Create(_creator, "admin", "Admin");
        await Sightings(_creatorAccount, Entry(Player, "Yellow", reason: "制作者原因"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Sightings(owner, Entry(Player, "Red", reason: "服主新原因"));
        await Sightings(admin, Entry(Player, "Orange", reason: "管理员原因"));
        var metaJson = await Json(_anonymous, "/api/tiers/meta");
        AssertExactFields(metaJson, "version", "updatedAt", "count");
        var snapshot = await Json(_anonymous, "/api/tiers/snapshot");
        AssertExactFields(snapshot, "version", "updatedAt", "items");
        var row = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
        AssertExactFields(row, "steamId64", "nickname", "tier", "reason", "positiveWeight", "negativeWeight",
            "netScore", "voteCount", "updatedAt");
        Assert.Equal(JsonValueKind.Number, row.GetProperty("steamId64").ValueKind);
        Assert.Equal(Player, row.GetProperty("steamId64").GetInt64());
        Assert.Equal("Red", row.GetProperty("tier").GetString());
        Assert.Equal("服主新原因；制作者原因", row.GetProperty("reason").GetString());
        var parsed = snapshot.Deserialize<ClientSnapshot>(ClientJson)!;
        Assert.Equal((await Meta()).Version, parsed.Version);
        Assert.Equal(8, Assert.Single(parsed.Items).NegativeWeight);

        var ownerClient = await SignIn(owner);
        var route = "/api/players/" + Player + "/pinned-reason";
        var adminClient = await SignIn(admin);
        await Expect(adminClient, route, HttpMethod.Put, HttpStatusCode.Forbidden, new { reason = "拒绝" });
        await Expect(ownerClient, route, HttpMethod.Put, HttpStatusCode.OK, new { reason = "置顶内容" });
        Assert.Equal("置顶内容", Assert.Single((await Snapshot()).Items).Reason);
        await Expect(ownerClient, route, HttpMethod.Put, HttpStatusCode.OK, new { reason = "" });
        Assert.Equal("服主新原因；制作者原因", Assert.Single((await Snapshot()).Items).Reason);
    }

    [Fact]
    public async Task WeightPreviewIsReadOnlyAndSavePublishesOneVersion()
    {
        await Sightings(_creatorAccount, Entry(Player, "Red"));
        var before = await Meta();
        var prediction = await Json(_creator, "/api/admin/weights/preview", HttpMethod.Post, WeightBody(8));
        Assert.Equal(1, prediction.GetProperty("changedCount").GetInt32());
        Assert.Equal(1, prediction.GetProperty("beforeCounts").GetProperty("Yellow").GetInt32());
        Assert.Equal(1, prediction.GetProperty("afterCounts").GetProperty("Red").GetInt32());
        var change = Assert.Single(prediction.GetProperty("changes").EnumerateArray());
        Assert.Equal(Player.ToString(), change.GetProperty("steamId64").GetString());
        Assert.Equal(-5, change.GetProperty("netScoreChange").GetDouble());
        Assert.Equal(before.Version, (await Meta()).Version);
        await Expect(_creator, "/api/admin/weights", HttpMethod.Put, HttpStatusCode.BadRequest, WeightBody(0.75));
        await Expect(_creator, "/api/admin/weights", HttpMethod.Put, HttpStatusCode.OK, WeightBody(8));
        Assert.Equal(before.Version + 1, (await Meta()).Version);
        Assert.Equal(ClientTier.Red, Assert.Single((await Snapshot()).Items).Tier);
    }

    [Fact]
    public async Task SyncSwitchRequiresAValidTokenAndRotationInvalidatesOldTokens()
    {
        await Expect(_anonymous, "/api/tiers/meta", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(_anonymous, "/api/tiers/snapshot", HttpMethod.Get, HttpStatusCode.OK);
        await Expect(_creator, "/api/admin/settings", HttpMethod.Put, HttpStatusCode.OK, new { requireTokenForSync = true });
        foreach (var route in new[] { "/api/tiers/meta", "/api/tiers/snapshot" })
        {
            await Expect(_anonymous, route, HttpMethod.Get, HttpStatusCode.Unauthorized);
            await Expect(_anonymous, route, HttpMethod.Get, HttpStatusCode.Unauthorized, token: "not-an-api-token");
            await Expect(_anonymous, route, HttpMethod.Get, HttpStatusCode.OK, token: _creatorAccount.Token);
        }
        var token = (await Json(_creator, "/api/auth/token", HttpMethod.Post)).GetProperty("apiToken").GetString();
        await Expect(_anonymous, "/api/tiers/meta", HttpMethod.Get, HttpStatusCode.Unauthorized, token: _creatorAccount.Token);
        await Expect(_anonymous, "/api/tiers/meta", HttpMethod.Get, HttpStatusCode.OK, token: token);
        await Expect(_creator, "/api/admin/settings", HttpMethod.Put, HttpStatusCode.OK, new { requireTokenForSync = false });
        await Expect(_anonymous, "/api/tiers/meta", HttpMethod.Get, HttpStatusCode.OK);
    }

    [Fact]
    public async Task AdminWritesRequireCsrfHeaderAndSetupCannotBeRepeated()
    {
        await Expect(_creator, "/api/admin/settings", HttpMethod.Put, HttpStatusCode.Forbidden,
            new { requireTokenForSync = true }, csrf: false);
        await Expect(_anonymous, "/api/auth/setup", HttpMethod.Post, HttpStatusCode.Conflict,
            new { username = "second", displayName = "Second", password = Password });
        await Expect(_creator, "/api/auth/logout", HttpMethod.Post, HttpStatusCode.OK);
        await Expect(_creator, "/api/players/overview", HttpMethod.Get, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RestartPreservesLocalSqliteDataAndStaticManagementPage()
    {
        await Sightings(_creatorAccount, Entry(Player, "Green"));
        var before = await Meta();
        await _app.DisposeAsync();
        _app = StartApp();
        await _app.StartAsync();
        _anonymous = Client();
        Assert.Equal(before, await Meta());
        Assert.Equal(Player, Assert.Single((await Snapshot()).Items).SteamId64);
        using var page = await _anonymous.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("TF2 MvM 云端评价管理台", await page.Content.ReadAsStringAsync());
        using var script = await _anonymous.GetAsync("/js/app.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
    }

    private string DatabaseFile => Path.Combine(_directory, "test.sqlite");

    private WebApplication StartApp(params string[] args) => AppHost.Build(
    [
        "--urls", "http://127.0.0.1:0",
        "--contentRoot", FindContentRoot(),
        "--DatabasePath", DatabaseFile,
        "--TF2MVM_INIT_CREATOR_USER=", "--TF2MVM_INIT_CREATOR_PASS=",
        "--Logging:LogLevel:Default", "Warning",
        .. args
    ], _clock, _steamVerifier, _steamProfiles);

    private static string FindContentRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var web = Path.Combine(dir.FullName, "src", "Tf2MvmCloudAdmin");
            if (Directory.Exists(Path.Combine(web, "wwwroot")))
                return web;
        }
        throw new DirectoryNotFoundException("找不到管理台 wwwroot。");
    }

    private HttpClient Client()
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(_app.Urls.Single())
        };
        _clients.Add(client);
        return client;
    }

    private async Task<Member> Create(HttpClient manager, string username, params string[] roles)
    {
        var data = await Json(manager, "/api/admin/members", HttpMethod.Post, new
        {
            username, displayName = username, password = Password, roles
        });
        return new Member(data.GetProperty("id").GetInt64(), username, data.GetProperty("apiToken").GetString()!);
    }

    private async Task<HttpClient> SignIn(Member account)
    {
        var client = Client();
        await Expect(client, "/api/auth/login", HttpMethod.Post, HttpStatusCode.OK,
            new { account.Username, password = Password });
        return client;
    }

    private ClientEntry Entry(long id, string? tier = null, string map = "mvm_bigrock",
        string server = "MvM Server", DateTimeOffset? seen = null, string reason = "测试原因") =>
        new(id, "Player" + (id - SteamBase), map, "mvm_bigrock_adv_broken_parts", server,
            seen ?? _clock.GetUtcNow(), tier is null ? null : Enum.Parse<ClientTier>(tier), reason);

    private Task<JsonElement> Sightings(Member account, params ClientEntry[] entries) =>
        Json(_anonymous, "/api/client/sightings", HttpMethod.Post, new { reporterSteamId64 = Reporter, entries }, account.Token);

    private static Task<JsonElement> Vote(HttpClient client, long id, string direction, string reason, int days = 0) =>
        Json(client, "/api/votes", HttpMethod.Post, new { steamId64 = id.ToString(), direction, reason, expiresInDays = days });

    private async Task<ClientMeta> Meta() =>
        (await Json(_anonymous, "/api/tiers/meta")).Deserialize<ClientMeta>(ClientJson)!;

    private async Task<ClientSnapshot> Snapshot() =>
        (await Json(_anonymous, "/api/tiers/snapshot")).Deserialize<ClientSnapshot>(ClientJson)!;

    private static object WeightBody(double creatorWeight = 3) =>
        new { creatorWeight, ownerWeight = 3, adminWeight = 2, evaluatorWeight = 1 };

    private static void AssertExactFields(JsonElement json, params string[] names) =>
        Assert.Equal(names.Order(), json.EnumerateObject().Select(field => field.Name).Order());

    private static async Task<JsonElement> Json(HttpClient client, string path, HttpMethod? method = null, object? body = null,
        string? token = null)
    {
        using var response = await Send(client, path, method ?? HttpMethod.Get, body, token);
        return await Body(response, HttpStatusCode.OK);
    }

    private static async Task Expect(HttpClient client, string path, HttpMethod method, HttpStatusCode status, object? body = null,
        string? token = null, bool csrf = true)
    {
        using var response = await Send(client, path, method, body, token, csrf);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{method} {path}: expected {status}, got {response.StatusCode}. {FailureBody(response, content)}");
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response, HttpStatusCode status)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"Expected {status}, got {response.StatusCode}. {FailureBody(response, content)}");
        using var json = JsonDocument.Parse(content);
        return json.RootElement.Clone();
    }

    private static string FailureBody(HttpResponseMessage response, string body) => response.IsSuccessStatusCode ? "" : body;

    private static Task<HttpResponseMessage> Send(HttpClient client, string path, HttpMethod method, object? body,
        string? token = null, bool csrf = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (csrf && method != HttpMethod.Get)
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (token is not null)
            request.Headers.Add("X-Api-Token", token);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: ClientJson);
        return SendAndDispose(client, request);
    }

    private static async Task<HttpResponseMessage> SendAndDispose(HttpClient client, HttpRequestMessage request)
    {
        using (request)
            return await client.SendAsync(request);
    }

    private static readonly JsonSerializerOptions ClientJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<ClientTier>(allowIntegerValues: false) }
    };

    private enum ClientTier { None, Reliable, Green, Yellow, Orange, Red }

    private sealed record Member(long Id, string Username, string Token);
    private sealed record ClientEntry(long SteamId64, string Nickname, string Map, string Mission, string ServerName,
        DateTimeOffset SeenAt, ClientTier? LocalTier, string Reason);
    private sealed record ClientMeta([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] int Count);
    private sealed record ClientSnapshot([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] IReadOnlyList<ClientRating> Items);
    private sealed record ClientRating(long SteamId64, string Nickname, ClientTier Tier, string Reason,
        double PositiveWeight, double NegativeWeight, double NetScore, int VoteCount, DateTimeOffset UpdatedAt);

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
    }
}
