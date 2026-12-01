using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class RatingAndAlertTests : IDisposable
{
    private const long Own = SteamIdentity.BaseId + 1;
    private const long Player = SteamIdentity.BaseId + 2;
    private const long Other = SteamIdentity.BaseId + 3;
    private const long Third = SteamIdentity.BaseId + 4;
    private static readonly DateTimeOffset Sample = new(2026, 11, 30, 3, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-ratings-").FullName;
    private string Database => Path.Combine(_directory, "teammates.db");

    [Fact]
    public void StageOneSettingsDefaultToRiskAlertsWithCloudOff()
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"), """{"Theme":"Light","AutoCheckUpdates":false}""");
        var store = new ConfigStore(_directory);
        var config = store.Load();
        Assert.True(config.EnableRiskAlerts);
        Assert.True(config.EnableAlertSound);
        Assert.Equal(0.85, config.AlertSoundVolume);
        Assert.False(config.LocalRatingOverridesCloudAlert);
        Assert.False(config.EnableCloudTierSync);
        Assert.Equal("", config.CloudServerUrl);
        Assert.Equal("tf2:mvm_warning", config.RedAlertSound);
        Assert.Equal("tf2:mvm_bomb_warning", config.OrangeAlertSound);
        const string protectedToken = "AQIDBA==";
        store.Save(config with { ProtectedCloudApiToken = protectedToken, EnableCloudTierSync = true });
        Assert.Equal(protectedToken, store.Load().ProtectedCloudApiToken);
        Assert.Equal("", ConfigStore.ReadSecret(ConfigStore.ProtectSecret("")));
        Assert.True(store.Load().EnableCloudTierSync);
        Assert.Equal(ThemeMode.Light, store.Load().Theme);
    }

    [Fact]
    public void PerformsLocalCrudWithoutChangingCreationDate()
    {
        var store = new StorageService(Database);
        store.UpsertLocalRating(Player, "队友", PlayerTier.Yellow, "需要配合");
        var first = Assert.Single(store.ReadLocalRatings());
        Assert.Equal(PlayerTier.Yellow, first.Tier);
        store.UpsertLocalRating(Player, "新昵称", PlayerTier.Orange, "挂机\n不点就绪");
        var updated = Assert.Single(store.ReadLocalRatings());
        Assert.Equal(first.CreatedAt, updated.CreatedAt);
        Assert.True(updated.UpdatedAt >= first.UpdatedAt);
        Assert.Equal("新昵称", updated.Nickname);
        Assert.Equal("挂机\n不点就绪", updated.Reason);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.UpsertLocalRating(Player, "", PlayerTier.Reliable, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.UpsertLocalRating(Player, "", PlayerTier.None, ""));
        Assert.True(store.DeleteLocalRating(Player));
        Assert.False(store.DeleteLocalRating(Player));
        Assert.Empty(store.ReadRatingMap());
    }

    [Fact]
    public void UpgradesOldDatabaseKeepsRatingsWithoutHistoryAndAttachesToAllRosters()
    {
        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE players (steamid64 INTEGER PRIMARY KEY, nickname TEXT NOT NULL,
                    first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL, match_count INTEGER NOT NULL, last_map TEXT NOT NULL);
                CREATE TABLE sessions (id INTEGER PRIMARY KEY, server_key TEXT NOT NULL, map TEXT NOT NULL,
                    started_at INTEGER NOT NULL, last_seen_at INTEGER NOT NULL, mission TEXT NOT NULL DEFAULT '');
                CREATE TABLE session_players (session_id INTEGER NOT NULL REFERENCES sessions(id),
                    steamid64 INTEGER NOT NULL REFERENCES players(steamid64), PRIMARY KEY(session_id, steamid64));
                INSERT INTO players VALUES ($id, '曾遇到', $time, $time, 1, 'mvm_decoy');
                INSERT INTO sessions VALUES (1, 'PORT', 'mvm_decoy', $time, $time, 'mvm_decoy_int');
                INSERT INTO session_players VALUES (1, $id);
                """;
            command.Parameters.AddWithValue("$id", Player);
            command.Parameters.AddWithValue("$time", Sample.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        var store = new StorageService(Database);
        store.UpsertLocalRating(Player, "本地昵称", PlayerTier.Green, "配合良好");
        store.UpsertLocalRating(Other, "未达标", PlayerTier.Orange, "曾在当前对局评价");
        store.ReplaceCloudRatings(10, Sample, [Cloud(Player, PlayerTier.Red), Cloud(Third, PlayerTier.Reliable)]);
        var history = Assert.Single(store.ReadPlayers());
        Assert.Equal(PlayerTier.Green, history.DisplayTier);
        Assert.Equal("本地+云端", history.RatingSourceLabel);
        var daily = Assert.Single(store.ReadPlayersByDate(DateOnly.FromDateTime(Sample.LocalDateTime)).Players);
        Assert.Equal(history.Rating, daily.Rating);
        var current = Assert.Single(store.ReadCurrentPlayers(Match(Other)));
        Assert.Equal(PlayerTier.Orange, current.DisplayTier);
        var rated = store.ReadRatedTeammates(new HashSet<long> { Other }).ToDictionary(entry => entry.SteamId64);
        Assert.Equal(3, rated.Count);
        Assert.Equal("曾遇到", rated[Player].Nickname);
        Assert.True(rated[Other].IsFriend);
        Assert.Equal(0, rated[Third].MatchCount);
        Assert.Equal("★ 可靠", rated[Third].DisplayTierLabel);
        Assert.True(store.DeletePlayer(Player));
        Assert.Empty(store.ReadPlayers());
        Assert.Equal(3, store.ReadRatedTeammates().Count);

        _ = new SessionTracker(store).Record(new StatusSnapshot("回合[4/6]", "192.0.2.2:27015", "mvm_decoy",
            [new StatusPlayer(Own, "我"), new StatusPlayer(Player, "再次遇到")]), Own, Sample.AddMinutes(30));
        Assert.NotEmpty(store.ReadPlayers());
        store.ClearAll();
        Assert.Empty(store.ReadPlayers());
        Assert.Equal(3, store.ReadRatingMap().Count);
        Assert.Equal(10, store.ReadCloudSyncState().Version);
    }

    [Fact]
    public void CloudReplacementRollsBackRowsAndVersionTogether()
    {
        var store = new StorageService(Database);
        store.UpsertLocalRating(Player, "本地", PlayerTier.Yellow, "本地理由");
        const string server = "https://tracker.example.test/";
        var cloudTime = Sample.AddDays(-1);
        store.ApplyCloudSnapshot(10, cloudTime, Sample, server, [Cloud(Player, PlayerTier.Red)]);
        var duplicate = Cloud(Other, PlayerTier.Orange);
        Assert.Throws<SqliteException>(() => store.ApplyCloudSnapshot(11, cloudTime.AddMinutes(1), Sample.AddMinutes(1),
            "https://other.example.test/", [duplicate, duplicate]));
        Assert.Equal(new CloudSyncState(10, Sample, 1, cloudTime, server, Sample), store.ReadCloudSyncState());
        Assert.Equal(Player, Assert.Single(store.ReadCloudRatings()).SteamId64);
        var restoredAt = Sample.AddMinutes(2);
        store.ApplyCloudSnapshot(1, cloudTime.AddDays(-1), restoredAt, server, [Cloud(Third, PlayerTier.Green)]);
        Assert.Equal(new CloudSyncState(1, restoredAt, 1, cloudTime.AddDays(-1), server, restoredAt), store.ReadCloudSyncState());
        Assert.Equal(Third, Assert.Single(store.ReadCloudRatings()).SteamId64);
        Assert.Equal(Player, Assert.Single(store.ReadLocalRatings()).SteamId64);
    }

    [Fact]
    public void DisplayPrefersLocalWhileAlertsResolveTheConfiguredRiskRule()
    {
        var local = Local(Player, PlayerTier.Green, "local good");
        var cloud = Cloud(Player, PlayerTier.Red);
        var summary = PlayerTierHelper.ResolveEffectiveDisplay(local, cloud);
        Assert.Equal(PlayerTier.Green, summary.DisplayTier);
        Assert.Equal("local good", summary.EffectiveReason);
        Assert.Contains("云端 · 红", summary.TierTooltip);
        Assert.Contains("local good", summary.TierTooltip);
        Assert.Contains("3 条评价", summary.TierTooltip);
        Assert.Equal(PlayerTier.Red, PlayerTierHelper.ResolveEffectiveDisplay(null, cloud).DisplayTier);
        Assert.Equal(PlayerTier.None, PlayerTierHelper.ResolveEffectiveDisplay(null, null).DisplayTier);
        Assert.Equal(new PlayerAlertRating(PlayerTier.Red, "cloud reason", "云端"),
            PlayerTierHelper.ResolveAlertTier(local, cloud, false));
        Assert.Null(PlayerTierHelper.ResolveAlertTier(local, cloud, true));
        Assert.Equal(new PlayerAlertRating(PlayerTier.Orange, "local good", "本地"),
            PlayerTierHelper.ResolveAlertTier(local with { Tier = PlayerTier.Orange }, cloud, true));
        Assert.Equal("本地+云端", PlayerTierHelper.ResolveAlertTier(local with { Tier = PlayerTier.Red }, cloud, false)?.Source);
        Assert.Equal("本地", PlayerTierHelper.ResolveAlertTier(local with { Tier = PlayerTier.Red }, cloud with { Tier = PlayerTier.Yellow }, false)?.Source);
    }

    [Fact]
    public void FormatsKnownVariablesOnceAndFallsBackWhenReasonIsBlank()
    {
        var ctx = new AlertTemplateContext("{reason}", Player, PlayerTier.Red, " ", "本地", "mvm_decoy");
        var rendered = MatchAlertService.FormatTemplate("{player}/{steamid}/{level}/{reason}/{source}/{map}/{unknown}", ctx);
        Assert.Equal($"{{reason}}/{Player}/红 · 高危/未填写原因/本地/mvm_decoy/{{unknown}}", rendered);
        Assert.Equal(63, TrayIconHost.TruncateNotification(new string('a', 70), 63).Length);
        Assert.Equal("a…", TrayIconHost.TruncateNotification("a🤖more", 3));
    }

    [Fact]
    public void CreatesAtMostOneAlertPerPlayerUntilMapSessionServerOrPresenceChanges()
    {
        var ratings = new Dictionary<long, PlayerRatingSummary>
        {
            [Player] = new(Local(Player, PlayerTier.Red), null),
            [Other] = new(null, Cloud(Other, PlayerTier.Orange)),
            [Third] = new(Local(Third, PlayerTier.Yellow), null)
        };
        var service = new MatchAlertService();
        var match = Match(Player, Other, Third);
        var config = new AppConfig();
        Assert.Empty(service.Evaluate(match, ratings, config with { EnableRiskAlerts = false }).Notifications);
        var batch = service.Evaluate(match, ratings, config);
        Assert.Equal(2, batch.Notifications.Count);
        Assert.Equal(PlayerTier.Red, batch.SoundTier);
        Assert.Equal(PlayerTier.Orange, batch.Notifications[1].Tier);
        Assert.Empty(service.Evaluate(match with { Players = [] }, ratings, config).Notifications);
        Assert.Empty(service.Evaluate(match, ratings, config).Notifications);
        match = match with { Map = "mvm_steel" };
        Assert.Equal(2, service.Evaluate(match, ratings, config).Notifications.Count);
        match = match with { StartedAt = match.StartedAt.AddMinutes(15) };
        Assert.Equal(2, service.Evaluate(match, ratings, config).Notifications.Count);
        match = match with { ServerKey = "other:27015" };
        Assert.Equal(2, service.Evaluate(match, ratings, config).Notifications.Count);
        Assert.Empty(service.Evaluate(null, ratings, config).Notifications);
        Assert.Equal(2, service.Evaluate(match, ratings, config).Notifications.Count);
    }

    [Fact]
    public void GroupsAtLeastThreeByHighestRiskAndIncludesAllReasons()
    {
        var config = new AppConfig { RedAlertTitle = "HIGH {map}" };
        var ratings = new Dictionary<long, PlayerRatingSummary>
        {
            [Player] = new(Local(Player, PlayerTier.Orange, "reason one"), null),
            [Other] = new(null, Cloud(Other, PlayerTier.Red)),
            [Third] = new(Local(Third, PlayerTier.Orange, "reason three"), null)
        };
        var batch = new MatchAlertService().Evaluate(Match(Player, Other, Third), ratings, config);
        var notification = Assert.Single(batch.Notifications);
        Assert.Equal("HIGH mvm_decoy", notification.Title);
        Assert.Contains("3 位风险队友", notification.Message);
        Assert.Contains("reason one", notification.Message);
        Assert.Contains("cloud reason", notification.Message);
        Assert.Contains("reason three", notification.Message);
        Assert.Equal(PlayerTier.Red, batch.SoundTier);
    }

    [Fact]
    public void SeparatelyAlertsForAPlayerWhoEntersAfterAnEarlierWarning()
    {
        var ratings = new Dictionary<long, PlayerRatingSummary>
        {
            [Player] = new(Local(Player, PlayerTier.Red), null),
            [Other] = new(Local(Other, PlayerTier.Orange), null)
        };
        var service = new MatchAlertService();
        var config = new AppConfig();
        Assert.Equal(PlayerTier.Red, Assert.Single(service.Evaluate(Match(Player), ratings, config).Notifications).Tier);
        var result = service.Evaluate(Match(Player, Other), ratings, config);
        Assert.Equal(PlayerTier.Orange, Assert.Single(result.Notifications).Tier);
        Assert.Equal(PlayerTier.Orange, result.SoundTier);
    }

    [Fact]
    public void ExportsJsonAndBomCsvAndMergesValidatedRatingsByTimestamp()
    {
        var path = Path.Combine(_directory, "ratings.json");
        var csv = Path.Combine(_directory, "ratings.csv");
        var store = new StorageService(Database);
        var older = Local(Player, PlayerTier.Yellow, "=SUM(1)\n第二行");
        RatingTransferService.ExportJson(path, [older]);
        using (var exported = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(1, exported.RootElement.GetProperty("version").GetInt32());
            Assert.Equal("Yellow", exported.RootElement.GetProperty("ratings")[0].GetProperty("tier").GetString());
        }
        RatingTransferService.ExportCsv(csv, [older]);
        Assert.True(File.ReadAllBytes(csv).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
        Assert.Contains("'=SUM(1)\n第二行", File.ReadAllText(csv));
        Assert.Equal(new RatingImportResult(1, 0, 0), RatingTransferService.ImportJson(path, store));
        Assert.Equal(new RatingImportResult(0, 0, 1), RatingTransferService.ImportJson(path, store));

        File.WriteAllText(path, $$"""
            {"version":1,"ratings":[
                {"steamId64":"{{Player}}","tier":"Red","reason":"新原因","createdAt":"2026-11-30T03:00:00Z","updatedAt":"2026-11-30T04:00:00Z"},
                {"steamId64":{{Other}},"tier":"Green","nickname":"新评价"},
                {"steamId64":{{Third}},"tier":"Reliable"},
                {"steamId64":123,"tier":"Yellow"},
                {"steamId64":{{Third}},"tier":"5"},
                {"steamId64":{{Third}},"tier":5}
            ]}
            """);
        Assert.Equal(new RatingImportResult(1, 1, 4), RatingTransferService.ImportJson(path, store));
        var updated = store.ReadRatingMap()[Player].Local!;
        Assert.Equal(older.CreatedAt, updated.CreatedAt);
        Assert.Equal(PlayerTier.Red, updated.Tier);
        Assert.Equal("新原因", updated.Reason);
        RatingTransferService.ExportJson(path, [older]);
        Assert.Equal(new RatingImportResult(0, 0, 1), RatingTransferService.ImportJson(path, store));
        Assert.Equal(PlayerTier.Red, store.ReadRatingMap()[Player].DisplayTier);
        File.WriteAllText(path, """{"version":2,"ratings":[]}""");
        Assert.Throws<InvalidDataException>(() => RatingTransferService.ImportJson(path, store));
    }

    private static LocalRating Local(long id, PlayerTier tier, string reason = "") => new(id, "local", tier, reason, Sample, Sample);
    private static CloudRating Cloud(long id, PlayerTier tier) => new(id, "cloud", tier, "cloud reason", 1, 4, -3, 3, Sample);
    private static CurrentMatch Match(params long[] ids) =>
        new("mvm_decoy", "mvm_decoy_int", 1, 6, false, Sample, null,
            ids.Select((id, index) => new CurrentTeammate(id, $"Player {index}", Sample, Sample)).ToList())
        {
            ServerKey = "server:27015", ServerName = "Fixture server"
        };

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
