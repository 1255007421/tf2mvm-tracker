using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class VpkAndCloudSyncTests : IDisposable
{
    private const long Player = SteamIdentity.BaseId + 11;
    private const string ApiToken = "offline-fixture-token";
    private static readonly DateTimeOffset Sample = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);
    private static readonly AppConfig Enabled = new() { EnableCloudTierSync = true, CloudServerUrl = "https://tracker.example.test/tiers/" };
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-vpk-cloud-").FullName;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ReadsInlineVpkPreloadAndBodyWithEntryOffsets(uint version)
    {
        using var vpk = new MemoryStream(BuildVpk(version, 0x7fff, 2, [1, 2], [3, 4, 5], [77, 88, 3, 4, 5]));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, Tf2VpkSoundExtractor.ExtractSound(vpk, @"SOUND\MVM\MVM_WARNING.WAV"));
        vpk.Position = 0;
        Assert.Null(Tf2VpkSoundExtractor.ExtractSound(vpk, "sound/unknown.wav"));
    }

    [Fact]
    public void ReadsExternalArchiveUsingTheThreeDigitArchiveNumber()
    {
        var index = Path.Combine(_directory, Tf2VpkSoundExtractor.IndexFileName);
        File.WriteAllBytes(index, BuildVpk(2, 7, 1, [1, 2], [3, 4], []));
        File.WriteAllBytes(Path.Combine(_directory, "tf2_sound_misc_007.vpk"), [0, 3, 4, 5]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Tf2VpkSoundExtractor.ExtractSound(index, "sound/mvm/mvm_warning.wav"));
    }

    [Fact]
    public void ReadsPreloadOnlyAndRejectsInvalidRangesAndHeaders()
    {
        using var preload = new MemoryStream(BuildVpk(1, 7, 1, [4, 5], [], []));
        Assert.Equal(new byte[] { 4, 5 }, Tf2VpkSoundExtractor.ExtractSound(preload, "sound/mvm/mvm_warning.wav"));
        using var badOffset = new MemoryStream(BuildVpk(2, 0x7fff, uint.MaxValue, [], [1, 2], [1, 2]));
        Assert.Throws<InvalidDataException>(() => Tf2VpkSoundExtractor.ExtractSound(badOffset, "sound/mvm/mvm_warning.wav"));
        var badHeaderBytes = BuildVpk(1, 7, 1, [], [3], []);
        badHeaderBytes[0] = 0;
        using var badHeader = new MemoryStream(badHeaderBytes);
        Assert.Throws<InvalidDataException>(() => Tf2VpkSoundExtractor.ExtractSound(badHeader, "sound/mvm/mvm_warning.wav"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FallbackIsAComplete22050HzMonoPcmWave(bool red)
    {
        var wav = Tf2VpkSoundExtractor.GenerateFallbackWavBytes(red);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22)));
        Assert.Equal(22050, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal(wav.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal(wav.Length - 44, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Contains(wav.Skip(44), value => value != 0);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8123", true)]
    [InlineData(" https://tracker.example.test/proxy/ ", true)]
    [InlineData("ftp://tracker.example.test", false)]
    [InlineData("https://user:pwd@tracker.example.test", false)]
    [InlineData("https://tracker.example.test/?query=true", false)]
    [InlineData("https://tracker.example.test/#fragment", false)]
    [InlineData("", false)]
    public void ValidatesHttpBaseAddresses(string raw, bool valid)
    {
        Assert.Equal(valid, CloudTierSyncService.TryNormalizeServerUrl(raw, out var url));
        if (valid)
            Assert.EndsWith("/", url!.AbsoluteUri);
    }

    [Fact]
    public async Task DefaultCloudSyncMakesNoRequestsEvenWhenAnAddressIsPresent()
    {
        var store = OpenStore();
        using var client = new HttpClient(new StubHandler(_ =>
            Task.FromException<HttpResponseMessage>(new InvalidOperationException("Unexpected offline HTTP request"))));
        var service = new CloudTierSyncService(store, client);
        var result = await service.SyncIfNeededAsync(Enabled with { EnableCloudTierSync = false }, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Disabled, result.Status);
        Assert.Equal(new CloudSyncState(0, null, 0), result.State);
    }

    [Fact]
    public async Task CloudSyncRetriesMetadataAndSnapshotConnectionFailuresDirectly()
    {
        var proxyRequests = 0;
        var directRequests = 0;
        using var primary = new HttpClient(new StubHandler(_ =>
        {
            proxyRequests++;
            return Task.FromException<HttpResponseMessage>(
                new HttpRequestException(HttpRequestError.ConnectionError, "Proxy connection failed"));
        }));
        using var direct = new HttpClient(new StubHandler(request =>
        {
            directRequests++;
            return IsMeta(request) ? Response(Meta(7, 1)) : Response(Snapshot(7, "Red"));
        }));
        var service = new CloudTierSyncService(OpenStore(), primary, directClient: direct,
            proxy: new WebProxy("http://127.0.0.1:7897"));

        var result = await service.SyncIfNeededAsync(Enabled, CancellationToken.None);

        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal(7, result.State.Version);
        Assert.Equal(2, proxyRequests);
        Assert.Equal(2, directRequests);
    }

    [Fact]
    public async Task CloudVoteRebuildsItsJsonBodyForTheDirectAttempt()
    {
        HttpRequestMessage? failedRequest = null;
        using var primary = new HttpClient(new StubHandler(request =>
        {
            failedRequest = request;
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("Proxy connection refused",
                new SocketException((int)SocketError.ConnectionRefused)));
        }));
        using var direct = new HttpClient(new StubHandler(async request =>
        {
            Assert.NotSame(failedRequest, request);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/api/client/votes", request.RequestUri!.AbsolutePath);
            Assert.Equal(ApiToken, Assert.Single(request.Headers.GetValues("X-Api-Token")));
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("Positive", payload.RootElement.GetProperty("direction").GetString());
            Assert.Equal("原始理由", payload.RootElement.GetProperty("reason").GetString());
            return Response("""{"version":9}""");
        }));
        var service = new CloudTierSyncService(OpenStore(), primary, directClient: direct,
            proxy: new WebProxy("http://127.0.0.1:7897"));

        var result = await service.SubmitCloudVoteAsync(Enabled.CloudServerUrl, ApiToken,
            new(Player, "队友", CloudVoteDirection.Positive, "原始理由", null), CancellationToken.None);

        Assert.Equal(9, result.Version);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task CloudVoteDoesNotRetryHttpErrorsDirectly(HttpStatusCode status)
    {
        using var primary = new HttpClient(new StubHandler(_ => new HttpResponseMessage(status)));
        using var direct = new HttpClient(new StubHandler(_ =>
            Task.FromException<HttpResponseMessage>(new InvalidOperationException("Unexpected direct request"))));
        var service = new CloudTierSyncService(OpenStore(), primary, directClient: direct,
            proxy: new WebProxy("http://127.0.0.1:7897"));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.SubmitCloudVoteAsync(
            Enabled.CloudServerUrl, ApiToken, new(Player, "", CloudVoteDirection.Positive, "", null), CancellationToken.None));

        Assert.Equal(status, error.StatusCode);
    }

    [Fact]
    public async Task ManualCloudCheckCanRunWhileAutomaticSyncIsOff()
    {
        var requests = 0;
        var store = OpenStore();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests++;
            return IsMeta(request) ? Response(Meta(0, 0)) : Response(Snapshot(0, "Red", empty: true));
        }));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(
            Enabled with { EnableCloudTierSync = false }, CancellationToken.None, manual: true);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal(Sample, result.State.CloudUpdatedAt);
        Assert.Equal(Enabled.CloudServerUrl, result.State.ServerUrl);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(13)]
    public async Task SameServerAndCloudTimestampReportsCurrentRegardlessOfVersion(long serverVersion)
    {
        var store = OpenStore();
        var synced = Sample.AddDays(1);
        var checkedAt = synced.AddHours(1);
        store.ApplyCloudSnapshot(12, Sample, synced, Enabled.CloudServerUrl, [CachedPlayer()]);
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/tiers/api/tiers/meta", request.RequestUri!.AbsolutePath);
            return Response(Meta(serverVersion, 1));
        }));
        var equivalentUrl = Enabled with { CloudServerUrl = Enabled.CloudServerUrl.TrimEnd('/') };
        var result = await new CloudTierSyncService(store, client, new FixedClock(checkedAt))
            .SyncIfNeededAsync(equivalentUrl, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Current, result.Status);
        Assert.Equal("云端分级库已是最新版本（v12）", result.StatusText);
        Assert.Equal(new CloudSyncState(12, synced, 1, Sample, Enabled.CloudServerUrl, checkedAt), result.State);
        Assert.Equal("original", Assert.Single(store.ReadCloudRatings()).Nickname);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task DownloadsSnapshotWhenCacheLacksCloudTimestampAndServerUrl(long serverVersion)
    {
        var store = OpenStore();
        store.ReplaceCloudRatings(12, Sample, [CachedPlayer()]);
        var calls = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.False(request.Headers.Contains("X-Api-Token"));
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            return path.EndsWith("/meta", StringComparison.Ordinal) ? Response(Meta(serverVersion, 1)) : Response(Snapshot(serverVersion, "Reliable"));
        }));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None);
        Assert.Equal(new[] { "/tiers/api/tiers/meta", "/tiers/api/tiers/snapshot" }, calls);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal($"云端分级库已更新至 v{serverVersion}（共 1 条）", result.StatusText);
        var cached = Assert.Single(store.ReadCloudRatings());
        Assert.Equal(PlayerTier.Reliable, cached.Tier);
        Assert.Equal(Player, cached.SteamId64);
        Assert.Equal(2.5, cached.PositiveWeight);
        Assert.Equal(Sample, cached.UpdatedAt);
        Assert.Equal(Sample, result.State.CloudUpdatedAt);
        Assert.Equal(Enabled.CloudServerUrl, result.State.ServerUrl);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task RebuildOrRestoreWithLowerVersionAndDifferentTimestampReplacesCache(int timeDelta)
    {
        var store = OpenStore();
        store.ApplyCloudSnapshot(10, Sample, Sample.AddHours(1), Enabled.CloudServerUrl, [CachedPlayer()]);
        var remoteTime = Sample.AddDays(timeDelta);
        using var client = new HttpClient(new StubHandler(request =>
            IsMeta(request) ? Response(Meta(1, 1, remoteTime)) : Response(Snapshot(1, "Red", remoteTime))));
        var localNow = Sample.AddDays(2);
        var result = await new CloudTierSyncService(store, client, new FixedClock(localNow))
            .SyncIfNeededAsync(Enabled, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal(new CloudSyncState(1, localNow, 1, remoteTime, Enabled.CloudServerUrl, localNow), result.State);
        Assert.Equal(PlayerTier.Red, Assert.Single(store.ReadCloudRatings()).Tier);
    }

    [Fact]
    public async Task SwitchingServersDownloadsEvenWhenCloudTimestampAndVersionMatch()
    {
        var store = OpenStore();
        store.ApplyCloudSnapshot(10, Sample, Sample.AddHours(1), Enabled.CloudServerUrl, [CachedPlayer()]);
        var moved = Enabled with { CloudServerUrl = "http://another.example.test:8410/rating" };
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("another.example.test", request.RequestUri!.Host);
            Assert.StartsWith("/rating/api/", request.RequestUri.AbsolutePath);
            return IsMeta(request) ? Response(Meta(10, 1)) : Response(Snapshot(10, "Orange"));
        }));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(moved, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal("http://another.example.test:8410/rating/", result.State.ServerUrl);
        Assert.Equal(PlayerTier.Orange, Assert.Single(store.ReadCloudRatings()).Tier);
    }

    [Fact]
    public async Task EmptyCacheDownloadsIfServerHasRowsEvenWhenUpdatedAtMatches()
    {
        var store = OpenStore();
        store.ApplyCloudSnapshot(10, Sample, Sample, Enabled.CloudServerUrl, []);
        using var client = new HttpClient(new StubHandler(request =>
            IsMeta(request) ? Response(Meta(10, 1)) : Response(Snapshot(10, "Reliable"))));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Single(store.ReadCloudRatings());
    }

    [Fact]
    public async Task SnapshotCanBeOlderThanMetaWhenCloudChangesBetweenRequests()
    {
        var store = OpenStore();
        var restoredTime = Sample.AddMinutes(-1);
        using var client = new HttpClient(new StubHandler(request =>
            IsMeta(request) ? Response(Meta(10, 9)) : Response(Snapshot(1, "Red", restoredTime))));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal(1, result.State.Version);
        Assert.Equal(restoredTime, result.State.CloudUpdatedAt);
    }

    [Fact]
    public async Task SnapshotFromSameTimestampMustMatchMetaCount()
    {
        var store = OpenStore();
        using var client = new HttpClient(new StubHandler(request =>
            IsMeta(request) ? Response(Meta(10, 2)) : Response(Snapshot(1, "Red"))));
        var cloud = new CloudTierSyncService(store, client);
        await Assert.ThrowsAsync<InvalidDataException>(() => cloud.SyncIfNeededAsync(Enabled, CancellationToken.None));
        Assert.Empty(store.ReadCloudRatings());
        Assert.Null(store.ReadCloudSyncState().LastCheckedAt);
    }

    [Fact]
    public async Task SuccessfulCloudVoteCanForceRefreshEvenWhenTimestampMatches()
    {
        var store = OpenStore();
        store.ApplyCloudSnapshot(10, Sample, Sample, Enabled.CloudServerUrl, [CachedPlayer()]);
        using var client = new HttpClient(new StubHandler(request =>
            IsMeta(request) ? Response(Meta(11, 1)) : Response(Snapshot(11, "Red"))));
        var cloud = new CloudTierSyncService(store, client);
        var result = await cloud.SyncIfNeededAsync(Enabled with { EnableCloudTierSync = false }, CancellationToken.None,
            manual: true, forceSnapshot: true);
        Assert.Equal(CloudSyncStatus.Updated, result.Status);
        Assert.Equal(PlayerTier.Red, Assert.Single(store.ReadCloudRatings()).Tier);
    }

    [Fact]
    public async Task InvalidSnapshotLeavesExistingCloudRowsAndVersionIntact()
    {
        var store = OpenStore();
        store.ReplaceCloudRatings(10, Sample, [CachedPlayer()]);
        using var client = new HttpClient(new StubHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal) ? Response(Meta(11, 1)) : Response(Snapshot(11, "Unknown"))));
        await Assert.ThrowsAsync<JsonException>(() =>
            new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None));
        Assert.Equal(new CloudSyncState(10, Sample, 1), store.ReadCloudSyncState());
        Assert.Equal("original", Assert.Single(store.ReadCloudRatings()).Nickname);
    }

    [Fact]
    public async Task CloudIdentityAndVotesUseExplicitEndpointsAndSendOnlyRatingFields()
    {
        using var client = new HttpClient(new StubHandler(async request =>
        {
            Assert.Equal(ApiToken, Assert.Single(request.Headers.GetValues("X-Api-Token")));
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/tiers/api/client/me", path);
                Assert.Null(request.Content);
                return Response($$"""{"id":7,"username":"tester","displayName":"测试员","steamId64":{{Player}},"roles":["Evaluator"],"canVote":true}""");
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal($"/tiers/api/client/votes/{Player}", path);
                Assert.Null(request.Content);
                return Response("""{"version":3}""");
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/tiers/api/client/votes", path);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var body = json.RootElement;
            Assert.Equal(new[] { "direction", "expiresInDays", "nickname", "reason", "steamId64" },
                body.EnumerateObject().Select(property => property.Name).Order());
            Assert.Equal(Player, body.GetProperty("steamId64").GetInt64());
            Assert.Equal("队友", body.GetProperty("nickname").GetString());
            Assert.Equal("Negative", body.GetProperty("direction").GetString());
            Assert.Equal("测试原因", body.GetProperty("reason").GetString());
            Assert.Equal(90, body.GetProperty("expiresInDays").GetInt32());
            return Response("""{"version":2}""");
        }));
        var service = new CloudTierSyncService(OpenStore(), client);
        var identity = await service.GetClientMeAsync(Enabled.CloudServerUrl, " " + ApiToken, CancellationToken.None);
        Assert.Equal(7, identity.Id);
        Assert.Equal("tester", identity.Username);
        Assert.Equal("测试员", identity.DisplayName);
        Assert.Equal(Player, identity.SteamId64);
        Assert.Equal("Evaluator", Assert.Single(identity.Roles));
        Assert.True(identity.CanVote);
        Assert.Equal(2, (await service.SubmitCloudVoteAsync(Enabled.CloudServerUrl, ApiToken,
            new(Player, "队友", CloudVoteDirection.Negative, "测试原因", 90), CancellationToken.None)).Version);
        Assert.Equal(3, (await service.RevokeCloudVoteAsync(Enabled.CloudServerUrl, ApiToken, Player, CancellationToken.None)).Version);
    }

    [Fact]
    public async Task CloudVoteBatchSendsOnlyRatingFieldsAndReadsSubmittedCountAndVersion()
    {
        using var client = new HttpClient(new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/tiers/api/client/votes/batch", request.RequestUri!.AbsolutePath);
            Assert.Equal(ApiToken, Assert.Single(request.Headers.GetValues("X-Api-Token")));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("items", Assert.Single(json.RootElement.EnumerateObject()).Name);
            var items = json.RootElement.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            foreach (var item in items.EnumerateArray())
                Assert.Equal(new[] { "direction", "expiresInDays", "nickname", "reason", "steamId64" },
                    item.EnumerateObject().Select(property => property.Name).Order());
            Assert.Equal(Player, items[0].GetProperty("steamId64").GetInt64());
            Assert.Equal("队友甲", items[0].GetProperty("nickname").GetString());
            Assert.Equal("挂机", items[0].GetProperty("reason").GetString());
            Assert.Equal("Negative", items[0].GetProperty("direction").GetString());
            Assert.Equal(90, items[0].GetProperty("expiresInDays").GetInt32());
            Assert.Equal(Player + 1, items[1].GetProperty("steamId64").GetInt64());
            Assert.Equal("Positive", items[1].GetProperty("direction").GetString());
            Assert.Equal(JsonValueKind.Null, items[1].GetProperty("expiresInDays").ValueKind);
            return Response("""{"submitted":2,"version":12}""");
        }));
        var service = new CloudTierSyncService(OpenStore(), client);
        var result = await service.SubmitCloudVoteBatchAsync(Enabled.CloudServerUrl, ApiToken,
            [new(Player, "队友甲", CloudVoteDirection.Negative, "挂机", 90),
                new(Player + 1, "队友乙", CloudVoteDirection.Positive, "配合", null)], CancellationToken.None);
        Assert.Equal(new CloudBatchVoteResult(2, 12), result);
    }

    [Fact]
    public async Task CloudVoteBatchAcceptsExactly5000Votes()
    {
        using var client = new HttpClient(new StubHandler(_ => Response("""{"submitted":5000,"version":12}""")));
        var service = new CloudTierSyncService(OpenStore(), client);
        var votes = Enumerable.Range(0, 5000).Select(offset =>
            new CloudVoteRequest(Player + offset, "", CloudVoteDirection.Positive, "", null)).ToArray();
        var result = await service.SubmitCloudVoteBatchAsync(Enabled.CloudServerUrl, ApiToken, votes, CancellationToken.None);
        Assert.Equal(5000, result.Submitted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5001)]
    public async Task CloudVoteBatchRejectsInvalidCountsBeforeSending(int count)
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var votes = Enumerable.Range(0, count).Select(offset =>
            new CloudVoteRequest(Player + offset, "", CloudVoteDirection.Positive, "", null)).ToArray();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SubmitCloudVoteBatchAsync(Enabled.CloudServerUrl, ApiToken, votes, CancellationToken.None));
        Assert.Contains("1 至 5000", error.Message);
    }

    [Fact]
    public async Task CloudVoteBatchRejectsDuplicateSteamIdsBeforeSending()
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SubmitCloudVoteBatchAsync(Enabled.CloudServerUrl, ApiToken,
                [new(Player, "", CloudVoteDirection.Positive, "", null),
                    new(Player, "", CloudVoteDirection.Negative, "", 30)], CancellationToken.None));
        Assert.Contains("重复的 SteamID64", error.Message);
    }

    [Theory]
    [InlineData(0L, (int)CloudVoteDirection.Positive, null, "SteamID64")]
    [InlineData(Player, 99, null, "评价方向")]
    [InlineData(Player, (int)CloudVoteDirection.Positive, 30, "观察期")]
    [InlineData(Player, (int)CloudVoteDirection.Negative, 45, "观察期")]
    public async Task CloudVoteBatchRejectsInvalidVoteBeforeSending(long steamId64, int direction, int? days, string message)
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitCloudVoteBatchAsync(
            Enabled.CloudServerUrl, ApiToken, [new(steamId64, "", (CloudVoteDirection)direction, "", days)], CancellationToken.None));
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "重新填写令牌")]
    [InlineData(HttpStatusCode.Forbidden, CloudTierSyncService.NoVotingRole)]
    public async Task CloudVoteBatchExplainsInvalidTokenOrMissingVotingRole(HttpStatusCode status, string message)
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(status)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.SubmitCloudVoteBatchAsync(
            Enabled.CloudServerUrl, ApiToken, [new(Player, "", CloudVoteDirection.Positive, "", null)], CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        Assert.Contains(message, error.Message);
    }

    [Theory]
    [InlineData("""{"submitted":0,"version":12}""")]
    [InlineData("""{"submitted":1,"version":-1}""")]
    public async Task CloudVoteBatchRejectsInvalidResponse(string json)
    {
        using var client = new HttpClient(new StubHandler(_ => Response(json)));
        var service = new CloudTierSyncService(OpenStore(), client);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.SubmitCloudVoteBatchAsync(
            Enabled.CloudServerUrl, ApiToken, [new(Player, "", CloudVoteDirection.Positive, "", null)], CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(90)]
    [InlineData(180)]
    public void LocalRatingsMapToPositiveGreenAndNegativeRedOrangeYellow(int days)
    {
        LocalRating[] ratings =
        [
            new(Player, "甲", PlayerTier.Red, "红级原因", Sample, Sample),
            new(Player + 1, "乙", PlayerTier.Orange, "橙级原因", Sample, Sample),
            new(Player + 2, "丙", PlayerTier.Yellow, "黄级原因", Sample, Sample),
            new(Player + 3, "丁", PlayerTier.Green, "绿级原因", Sample, Sample),
            new(Player + 4, "戊", PlayerTier.Reliable, "云端分级", Sample, Sample)
        ];
        var votes = CloudTierSyncService.MapLocalRatingsToCloudVotes(ratings, ratings.Select(r => r.Tier).ToHashSet(), days);
        Assert.Equal(new CloudVoteRequest[]
        {
            new(Player, "甲", CloudVoteDirection.Negative, "红级原因", days),
            new(Player + 1, "乙", CloudVoteDirection.Negative, "橙级原因", days),
            new(Player + 2, "丙", CloudVoteDirection.Negative, "黄级原因", days),
            new(Player + 3, "丁", CloudVoteDirection.Positive, "绿级原因", null)
        }, votes);

        var filtered = CloudTierSyncService.MapLocalRatingsToCloudVotes(ratings, new HashSet<PlayerTier> { PlayerTier.Orange }, days);
        Assert.Equal(votes[1], Assert.Single(filtered));
        Assert.Empty(CloudTierSyncService.MapLocalRatingsToCloudVotes(ratings, new HashSet<PlayerTier>(), days));
    }

    [Fact]
    public async Task MissingCloudAddressOrTokenNeverMakesAnIdentityRequest()
    {
        using var client = new HttpClient(new StubHandler(_ =>
            Task.FromException<HttpResponseMessage>(new InvalidOperationException("Unexpected identity request"))));
        var service = new CloudTierSyncService(OpenStore(), client);
        var missingAddress = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetClientMeAsync("", ApiToken, CancellationToken.None));
        Assert.Contains("预警与云端设置", missingAddress.Message);
        var missingToken = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.GetClientMeAsync(Enabled.CloudServerUrl, " ", CancellationToken.None));
        Assert.Contains("填写访问令牌", missingToken.Message);
    }

    [Fact]
    public async Task UnauthorizedTokenIncludesActionableSettingsMessage()
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.GetClientMeAsync(Enabled.CloudServerUrl, ApiToken, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("重新填写令牌", error.Message);
    }

    [Fact]
    public async Task ReadOnlyCloudIdentityIsReportedAndVoteOperationsExplainForbidden()
    {
        using var client = new HttpClient(new StubHandler(request => request.Method == HttpMethod.Get
            ? Response("""{"id":8,"username":"viewer","displayName":"只读","steamId64":null,"roles":[],"canVote":false}""")
            : new HttpResponseMessage(HttpStatusCode.Forbidden)));
        var service = new CloudTierSyncService(OpenStore(), client);
        var identity = await service.GetClientMeAsync(Enabled.CloudServerUrl, ApiToken, CancellationToken.None);
        Assert.False(identity.CanVote);
        Assert.Empty(identity.Roles);
        var writes = new Func<Task<CloudVoteResult>>[]
        {
            () => service.SubmitCloudVoteAsync(Enabled.CloudServerUrl, ApiToken,
                new(Player, "", CloudVoteDirection.Positive, "", null), CancellationToken.None),
            () => service.RevokeCloudVoteAsync(Enabled.CloudServerUrl, ApiToken, Player, CancellationToken.None)
        };
        foreach (var write in writes)
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(write);
            Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
            Assert.Equal(CloudTierSyncService.NoVotingRole, error.Message);
        }
    }

    private StorageService OpenStore() => new(Path.Combine(_directory, "teammates.db"));
    private static CloudRating CachedPlayer() => new(Player, "original", PlayerTier.Green, "", 1, 0, 1, 1, Sample);
    private static bool IsMeta(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal);
    private static string Meta(long version, int count, DateTimeOffset? updatedAt = null) =>
        JsonSerializer.Serialize(new { version, updatedAt = updatedAt ?? Sample, count });
    private static string Snapshot(long version, string tier, DateTimeOffset? updatedAt = null, bool empty = false)
    {
        object[] items = empty ? [] : [new
        {
            steamId64 = Player, nickname = "cloud", tier, reason = "配合", positiveWeight = 2.5,
            negativeWeight = 1, netScore = 1.5, voteCount = 3, updatedAt = Sample
        }];
        return JsonSerializer.Serialize(new { version, updatedAt = updatedAt ?? Sample, items });
    }

    private static HttpResponseMessage Response(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> sync) : this(request => Task.FromResult(sync(request))) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static byte[] BuildVpk(uint version, ushort archiveIndex, uint offset, byte[] preload, byte[] body, byte[] inline)
    {
        using var tree = new MemoryStream();
        using (var leaf = new BinaryWriter(tree, Encoding.ASCII, leaveOpen: true))
        {
            leaf.Write("wav\0sound/mvm\0mvm_warning\0"u8);
            leaf.Write(0u);
            leaf.Write((ushort)preload.Length);
            leaf.Write(archiveIndex);
            leaf.Write(offset);
            leaf.Write((uint)body.Length);
            leaf.Write((ushort)0xffff);
            leaf.Write(preload);
            leaf.Write(new byte[3]);
        }
        using var vpk = new MemoryStream();
        using var writer = new BinaryWriter(vpk);
        writer.Write(0x55AA1234u);
        writer.Write(version);
        writer.Write((uint)tree.Length);
        if (version == 2)
        {
            writer.Write((uint)inline.Length);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(0u);
        }
        writer.Write(tree.ToArray());
        writer.Write(inline);
        return vpk.ToArray();
    }

    [Fact]
    public void ExcludesOwnSteamIdsFromRatedTeammatesAndCloudBatchMapping()
    {
        var storage = new StorageService(Path.Combine(_directory, "self-filter.db"));
        var ownLocal = SteamIdentity.BaseId + 77;
        var ownCloud = SteamIdentity.BaseId + 88;
        var teammate = SteamIdentity.BaseId + 99;
        var now = DateTimeOffset.UtcNow;

        storage.ReplaceCloudRatings(3, now, [
            new(ownLocal, "本人本地号", PlayerTier.Red, "别人对我的评价", 0, 8, -8, 3, now),
            new(ownCloud, "本人云端号", PlayerTier.Yellow, "观察中", 0, 3, -3, 1, now),
            new(teammate, "真实队友", PlayerTier.Green, "配合很好", 3, 0, 3, 1, now)
        ]);
        storage.UpsertLocalRating(ownLocal, "本人本地号", PlayerTier.Green, "试图给自己刷绿");
        storage.UpsertLocalRating(teammate, "真实队友", PlayerTier.Orange, "挂机");

        var excluded = new HashSet<long> { ownLocal, ownCloud };
        var visible = storage.ReadRatedTeammates(excludedSteamIds: excluded);
        var single = Assert.Single(visible);
        Assert.Equal(teammate, single.SteamId64);

        var mapped = CloudTierSyncService.MapLocalRatingsToCloudVotes(
            storage.ReadLocalRatings(),
            new HashSet<PlayerTier> { PlayerTier.Red, PlayerTier.Orange, PlayerTier.Yellow, PlayerTier.Green },
            negativeObservationDays: 30,
            excludedSteamIds: excluded);
        var vote = Assert.Single(mapped);
        Assert.Equal(teammate, vote.SteamId64);
        Assert.Equal(CloudVoteDirection.Negative, vote.Direction);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
