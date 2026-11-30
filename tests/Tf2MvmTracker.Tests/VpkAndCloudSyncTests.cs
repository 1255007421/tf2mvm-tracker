using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class VpkAndCloudSyncTests : IDisposable
{
    private const long Own = SteamIdentity.BaseId + 10;
    private const long Player = SteamIdentity.BaseId + 11;
    private const long RatedOnly = SteamIdentity.BaseId + 12;
    private const long LiveOnly = SteamIdentity.BaseId + 13;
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
    public async Task ManualCloudCheckCanRunWhileAutomaticSyncIsOff()
    {
        var requests = 0;
        var store = OpenStore();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests++;
            Assert.EndsWith("/api/tiers/meta", request.RequestUri!.AbsolutePath);
            return Response(Meta(0, 0));
        }));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(
            Enabled with { EnableCloudTierSync = false }, CancellationToken.None, manual: true);
        Assert.Equal(CloudSyncStatus.Current, result.Status);
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    public async Task SameOrOlderRemoteVersionReportsCurrentWithoutDownloading(long serverVersion)
    {
        var store = OpenStore();
        store.ReplaceCloudRatings(12, Sample, []);
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/tiers/api/tiers/meta", request.RequestUri!.AbsolutePath);
            return Response(Meta(serverVersion, 0));
        }));
        var result = await new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None);
        Assert.Equal(CloudSyncStatus.Current, result.Status);
        Assert.Equal("云端分级库已是最新版本（v12）", result.StatusText);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task DownloadsAndStoresAFullSnapshotWhenVersionAdvancesOrInitialZeroHasRows(long serverVersion)
    {
        var store = OpenStore();
        if (serverVersion > 0)
            store.ReplaceCloudRatings(serverVersion - 1, Sample, []);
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
    }

    [Fact]
    public async Task InvalidSnapshotLeavesExistingCloudRowsAndVersionIntact()
    {
        var store = OpenStore();
        store.ReplaceCloudRatings(10, Sample, [new(Player, "original", PlayerTier.Green, "", 1, 0, 1, 1, Sample)]);
        using var client = new HttpClient(new StubHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal) ? Response(Meta(11, 1)) : Response(Snapshot(11, "Unknown"))));
        await Assert.ThrowsAsync<JsonException>(() =>
            new CloudTierSyncService(store, client).SyncIfNeededAsync(Enabled, CancellationToken.None));
        Assert.Equal(new CloudSyncState(10, Sample, 1), store.ReadCloudSyncState());
        Assert.Equal("original", Assert.Single(store.ReadCloudRatings()).Nickname);
    }

    [Fact]
    public async Task PostsOnlyRealMvmSightingsWithTheConfiguredTokenAndProtocolFields()
    {
        var store = OpenStore();
        var tracker = new SessionTracker(store);
        tracker.MarkBoundary(startedMission: "mvm_decoy_int");
        tracker.Record(new StatusSnapshot("回合[4/6]", "192.0.2.9:27015", "mvm_decoy",
            [new(Own, "我"), new(Player, "已记录队友")]), Own, Sample);
        store.UpsertLocalRating(Player, "已记录队友", PlayerTier.Orange, "本地原因");
        store.UpsertLocalRating(RatedOnly, "仅有评价", PlayerTier.Red, "无对局记录");
        store.ReplaceCloudRatings(12, Sample, [new(LiveOnly, "云端记录", PlayerTier.Red, "cloud only", 0, 3, -3, 1, Sample)]);

        var live = new CurrentMatch("mvm_steel", "mvm_steel_expert", 1, 6, false, Sample.AddMinutes(5), null,
            [new(LiveOnly, "当前队友", Sample.AddMinutes(5), Sample.AddMinutes(6))])
            { ServerKey = "live:27015", ServerName = "当前服务器" };
        const string rawToken = "offline-fixture-token";
        using var client = new HttpClient(new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/tiers/api/client/sightings", request.RequestUri!.AbsolutePath);
            Assert.Equal(rawToken, Assert.Single(request.Headers.GetValues("X-Api-Token")));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(Own, json.RootElement.GetProperty("reporterSteamId64").GetInt64());
            var entries = json.RootElement.GetProperty("entries").EnumerateArray().ToDictionary(row => row.GetProperty("steamId64").GetInt64());
            Assert.Equal(2, entries.Count);
            Assert.False(entries.ContainsKey(RatedOnly));
            Assert.Equal("Orange", entries[Player].GetProperty("localTier").GetString());
            Assert.Equal("本地原因", entries[Player].GetProperty("reason").GetString());
            Assert.Equal("mvm_decoy_int", entries[Player].GetProperty("mission").GetString());
            Assert.Equal("mvm_steel", entries[LiveOnly].GetProperty("map").GetString());
            Assert.Equal("当前服务器", entries[LiveOnly].GetProperty("serverName").GetString());
            Assert.Equal(Sample.AddMinutes(6), entries[LiveOnly].GetProperty("seenAt").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, entries[LiveOnly].GetProperty("localTier").ValueKind);
            return Response("""{"accepted":2,"skipped":0,"message":"ok"}""");
        }));
        var service = new CloudTierSyncService(store, client);
        Assert.Empty(service.PrepareSightings(live, Own, RatedOnly));
        Assert.Single(service.PrepareSightings(tracker.Current, Own));
        var entries = service.PrepareSightings(live, Own);
        var result = await service.UploadSightingsAsync(Enabled.CloudServerUrl, rawToken, Own, entries, CancellationToken.None);
        Assert.Equal(new SightingUploadResult(2, 0, "ok"), result);
    }

    private StorageService OpenStore() => new(Path.Combine(_directory, "teammates.db"));
    private static string Meta(long version, int count) => $$"""{"version":{{version}},"updatedAt":"2026-11-30T08:00:00Z","count":{{count}}}""";
    private static string Snapshot(long version, string tier) => $$"""
        {"version":{{version}},"updatedAt":"2026-11-30T08:00:00Z","items":[{"steamId64":{{Player}},"nickname":"cloud","tier":"{{tier}}",
        "reason":"配合","positiveWeight":2.5,"negativeWeight":1,"netScore":1.5,"voteCount":3,"updatedAt":"2026-11-30T08:00:00Z"}]}
        """;
    private static HttpResponseMessage Response(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> sync) : this(request => Task.FromResult(sync(request))) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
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

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
