using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class SessionTrackerTests : IDisposable
{
    private const long OwnId = SteamIdentity.BaseId + 9001;
    private const long TeammateId = SteamIdentity.BaseId + 9002;
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-tests-").FullName;
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T12:00:00Z");

    [Fact]
    public void RepeatedSnapshotsRefreshNameAndResumeSameSessionAfterRestart()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.Record(Snapshot(), OwnId, Start);
        tracker.Record(Snapshot(name: "新昵称"), OwnId, Start.AddMinutes(10));
        new SessionTracker(OpenStorage()).Record(Snapshot(name: "最后昵称"), OwnId, Start.AddMinutes(30));

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(TeammateId, player.SteamId64);
        Assert.Equal("最后昵称", player.Nickname);
        Assert.Equal(Start, player.FirstSeen);
        Assert.Equal(Start.AddMinutes(30), player.LastSeen);
        Assert.Equal(1, player.MatchCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    public async Task SimultaneousCaptureCreatesOneSessionAndOneMembership(bool separateTrackers, int delayMilliseconds)
    {
        var storage = OpenStorage();
        var rcon = new SessionTracker(storage);
        var log = separateTrackers ? new SessionTracker(OpenStorage()) : rcon;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var qualifiedRoster = StatusParserTests.Roster.Replace("测试服务器", "测试服务器 Wave 4/6");
        var rconRoster = Assert.IsType<StatusSnapshot>(StatusParser.Parse(qualifiedRoster));
        var logRoster = Assert.IsType<StatusSnapshot>(
            StatusParser.Parse(qualifiedRoster.Replace("[U:1:9002]", "STEAM_0:0:4501")));
        var lastSeen = Start.AddMilliseconds(delayMilliseconds);

        var captures = new[] { CaptureAsync(rcon, rconRoster, Start), CaptureAsync(log, logRoster, lastSeen) };
        ready.SetResult();
        await Task.WhenAll(captures);

        Assert.False(log.Record(logRoster, OwnId, lastSeen));
        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(TeammateId, player.SteamId64);
        Assert.Equal(1, player.MatchCount);
        Assert.Equal(Start, player.FirstSeen);
        Assert.Equal(lastSeen, player.LastSeen);
        AssertSingleSessionAndMembership();

        async Task CaptureAsync(SessionTracker tracker, StatusSnapshot roster, DateTimeOffset time)
        {
            await ready.Task.ConfigureAwait(false);
            tracker.Record(roster, OwnId, time);
        }
    }

    [Fact]
    public void EarlierDuplicateDoesNotRegressRecentFieldsOrStartAnotherSession()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        var lastSeen = Start.AddMilliseconds(2);
        tracker.Record(Snapshot(name: "新昵称", hostname: "Wave 4/6"), OwnId, lastSeen);
        tracker.Record(Snapshot(name: "旧昵称", hostname: "Wave 4/6"), OwnId, Start);

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(1, player.MatchCount);
        Assert.Equal("新昵称", player.Nickname);
        Assert.Equal(Start, player.FirstSeen);
        Assert.Equal(lastSeen, player.LastSeen);
        AssertSingleSessionAndMembership();
    }

    [Fact]
    public void ContinuousLongRunAndWaveHostnameUpdatesCountAsOneMap()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.Record(Snapshot(hostname: "[社区服] MvM-[等待中...]"), OwnId, Start);
        Assert.Equal(Start, tracker.Current?.StartedAt);
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[1/6]"), OwnId, Start.AddMinutes(5));
        Assert.Equal(Start, tracker.Current?.StartedAt);
        Assert.Empty(storage.ReadPlayers());
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[4/6]"), OwnId, Start.AddMinutes(45));
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[6/6]"), OwnId, Start.AddMinutes(90));

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(1, player.MatchCount);
        Assert.Equal(Start.AddMinutes(90), player.LastSeen);
    }

    [Fact]
    public void MissingSteamIdKeepsTheCurrentMatchAndDoesNotRepeatRiskAlerts()
    {
        const string maskedAddress = "?.?.?.?:? (public IP from Steam: 124.221.61.195)";
        const string steamIdLine = "\nsteamid : [G:1:16619729]";
        var roster = StatusParserTests.Roster.Replace("测试服务器", "[好时光服务器] 回合[4/6]")
            .Replace("192.0.2.10:27015 (public ip: 192.0.2.10)", maskedAddress + steamIdLine);
        var complete = Assert.IsType<StatusSnapshot>(StatusParser.Parse(roster));
        var missingSteamId = Assert.IsType<StatusSnapshot>(StatusParser.Parse(roster.Replace(steamIdLine, "")
            .Replace("回合[4/6]", "回合[5/6]")));
        Assert.Equal("[G:1:16619729]", complete.Address);
        Assert.Equal("124.221.61.195", missingSteamId.Address);

        var tracker = new SessionTracker(OpenStorage());
        var alerts = new MatchAlertService();
        var config = new AppConfig();
        var ratings = new Dictionary<long, PlayerRatingSummary>
        {
            [TeammateId] = new(new(TeammateId, "队友", PlayerTier.Red, "测试", Start, Start), null)
        };
        tracker.Record(complete, OwnId, Start);
        var first = Assert.IsType<CurrentMatch>(tracker.Current);
        Assert.NotNull(first.SessionId);
        Assert.Single(alerts.Evaluate(first, ratings, config).Notifications);

        tracker.Record(missingSteamId, OwnId, Start.AddMinutes(1));
        AssertSameMatch(5);
        tracker.Record(complete with { Hostname = "[好时光服务器] 回合[6/6]" }, OwnId, Start.AddMinutes(2));
        AssertSameMatch(6);
        AssertSingleSessionAndMembership();

        void AssertSameMatch(int wave)
        {
            var current = Assert.IsType<CurrentMatch>(tracker.Current);
            Assert.Equal(first.StartedAt, current.StartedAt);
            Assert.Equal(first.SessionId, current.SessionId);
            Assert.Equal(first.ServerKey, current.ServerKey);
            Assert.Equal(wave, current.Wave);
            Assert.Empty(alerts.Evaluate(current, ratings, config).Notifications);
        }
    }

    [Fact]
    public void SameHostnameBridgesUnrelatedKeyTypesAndLearnedAliasResumesAfterRestart()
    {
        var tracker = new SessionTracker(OpenStorage());
        tracker.Record(Snapshot(address: "[G:1:16619729]", hostname: "[好时光服务器] Wave 4/6"), OwnId, Start);
        var first = Assert.IsType<CurrentMatch>(tracker.Current);
        var ipOnly = Snapshot(address: "124.221.61.195", hostname: "[好时光服务器] Wave 5/6");
        tracker.Record(ipOnly, OwnId, Start.AddMinutes(1));
        Assert.Equal(first.SessionId, tracker.Current?.SessionId);

        var restarted = new SessionTracker(OpenStorage());
        restarted.Record(ipOnly with { Hostname = "Renamed server Wave 6/6" }, OwnId, Start.AddMinutes(2));
        Assert.Equal(first.SessionId, restarted.Current?.SessionId);
        Assert.Equal(Start, restarted.Current?.StartedAt);
        Assert.Equal(first.ServerKey, restarted.Current?.ServerKey);
        AssertSingleSessionAndMembership();
    }

    [Theory]
    [InlineData("[G:1:16619729]", "[G:1:16619730]")]
    [InlineData("124.221.61.195:27015", "124.221.61.195:27016")]
    public void SharedHostnameAndPublicIpDoNotMergeDifferentServers(string firstAddress, string secondAddress)
    {
        var tracker = new SessionTracker(OpenStorage());
        var snapshot = Snapshot(address: firstAddress, hostname: "Shared hostname Wave 4/6") with
        {
            ServerAliases = ["124.221.61.195"]
        };
        tracker.Record(snapshot, OwnId, Start);
        tracker.Record(snapshot with { Address = secondAddress }, OwnId, Start.AddMinutes(1));

        Assert.Equal(Start.AddMinutes(1), tracker.Current?.StartedAt);
        AssertDatabaseCounts(2, 2);
    }

    [Fact]
    public void WaitingHostnameWithoutAddressPreservesMatchAndDoesNotUseUnknownWaveTimer()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        var snapshot = Snapshot(hostname: "[社区服] MvM-[等待中...]", address: "");
        tracker.Record(snapshot, OwnId, Start);
        tracker.Record(snapshot, OwnId, Start.AddMinutes(6));
        Assert.True(tracker.Current?.WaitingForWave);
        AssertDatabaseCounts(0, 0);
        tracker.Record(snapshot with { Hostname = "[社区服] MvM-回合[1/6]" }, OwnId, Start.AddMinutes(8));
        Assert.Equal(Start, tracker.Current?.StartedAt);
        AssertDatabaseCounts(0, 0);
        tracker.Record(snapshot with { Hostname = "[社区服] MvM-回合[4/6]" }, OwnId, Start.AddMinutes(10));
        AssertDatabaseCounts(1, 1);
        Assert.Equal(Start, Assert.Single(storage.ReadEncounters(TeammateId)).StartedAt);
    }

    [Fact]
    public void SameMapDifferentMissionBoundaryAndOfflineGapCountSeparately()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);

        // Mission 1 on mvm_hbr_b5a (3 waves) + initial mission announcement stays 1.
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[1/3]"), OwnId, Start);
        Assert.False(tracker.MarkMissionAnnouncement());
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[2/3]"), OwnId, Start.AddMinutes(5));
        Assert.Equal(1, Assert.Single(storage.ReadPlayers()).MatchCount);

        // Different mission on same map detected via wave total (3 -> 5) -> 2.
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[1/5]"), OwnId, Start.AddMinutes(10));
        Assert.Equal(1, Assert.Single(storage.ReadPlayers()).MatchCount);
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "回合[3/5]"), OwnId, Start.AddMinutes(11));
        Assert.Equal(2, Assert.Single(storage.ReadPlayers()).MatchCount);

        // Explicit boundary (mission completed/restarted or disconnect & rejoin same map) -> 3.
        tracker.MarkBoundary();
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "回合[3/5]"), OwnId, Start.AddMinutes(12));
        Assert.Equal(3, Assert.Single(storage.ReadPlayers()).MatchCount);

        // Subsequent mission announcement on same map -> 4.
        Assert.False(tracker.MarkMissionAnnouncement());
        Assert.True(tracker.MarkMissionAnnouncement());
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "回合[3/5]"), OwnId, Start.AddMinutes(15));
        Assert.Equal(4, Assert.Single(storage.ReadPlayers()).MatchCount);

        // App offline > 20 minutes then returning to same map -> 5.
        new SessionTracker(OpenStorage()).Record(Snapshot(map: "mvm_hbr_b5a", hostname: "回合[3/5]"),
            OwnId, Start.AddMinutes(40));
        Assert.Equal(5, Assert.Single(storage.ReadPlayers()).MatchCount);
    }

    [Fact]
    public void NewMapNewServerAndGraceExpiryCreateNewSessions()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.Record(Snapshot(hostname: "Wave 4/6"), OwnId, Start);
        tracker.Record(Snapshot(map: "mvm_decoy", hostname: "Wave 4/6"), OwnId, Start.AddMinutes(1));
        var nextServer = Snapshot(map: "mvm_decoy", address: "192.0.2.21:27015", hostname: "Wave 4/6");
        tracker.Record(nextServer, OwnId, Start.AddMinutes(2));
        tracker.MarkBoundary();
        new SessionTracker(OpenStorage()).Record(nextServer, OwnId, Start.AddMinutes(3));
        new SessionTracker(OpenStorage()).Record(nextServer, OwnId, Start.AddMinutes(24));
        tracker.Record(Snapshot(hostname: "Wave 4/6"), OwnId, Start.AddMinutes(25));

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(6, player.MatchCount);
        Assert.Equal("mvm_mannworks", player.LastMap);
    }

    [Fact]
    public void SkipsUnknownIdentityAndNonMvmAndCountsReturnToMvm()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        Assert.False(tracker.Record(Snapshot(hostname: "Wave 4/6"), null, Start));
        Assert.Empty(storage.ReadPlayers());
        tracker.Record(Snapshot(hostname: "Wave 4/6"), OwnId, Start);
        Assert.False(tracker.Record(Snapshot(map: "cp_process", name: "忽略"), OwnId, Start.AddMinutes(1)));
        tracker.Record(Snapshot(hostname: "Wave 4/6"), OwnId, Start.AddMinutes(2));
        Assert.Equal(2, Assert.Single(storage.ReadPlayers()).MatchCount);
    }

    [Fact]
    public void EncounterHistoryTracksMissionsSupportsDeleteAndClearAll()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);

        tracker.Record(Snapshot(map: "mvm_gd_caster2", hostname: "[社区服] MvM-回合[1/6]"), OwnId, Start);
        tracker.Record(Snapshot(map: "mvm_gd_caster2", hostname: "[社区服] MvM-回合[6/6]"), OwnId, Start.AddMinutes(16));
        // Mission completes -> backfills exact mission name onto finished session and opens boundary.
        tracker.MarkBoundary(completedMission: "mvm_gd_caster2_1_norm_melting_point");

        tracker.MarkBoundary(startedMission: "mvm_decoy_intermediate");
        tracker.Record(Snapshot(map: "mvm_decoy", hostname: "官方服务器"), OwnId, Start.AddMinutes(20));
        tracker.Record(Snapshot(map: "mvm_decoy", hostname: "官方服务器"), OwnId, Start.AddMinutes(25));

        var encounters = storage.ReadEncounters(TeammateId);
        Assert.Equal(2, encounters.Count);
        Assert.Equal("mvm_decoy", encounters[0].Map);
        Assert.Equal("mvm_decoy_intermediate", encounters[0].Mission);
        Assert.Equal("mvm_gd_caster2", encounters[1].Map);
        Assert.Equal("mvm_gd_caster2_1_norm_melting_point", encounters[1].Mission);
        Assert.Equal(Start, encounters[1].StartedAt);
        Assert.Equal(Start.AddMinutes(16), encounters[1].LastSeenAt);

        Assert.True(storage.DeletePlayer(TeammateId));
        Assert.Empty(storage.ReadPlayers());
        Assert.Empty(storage.ReadEncounters(TeammateId));

        tracker.Reset();
        tracker.Record(Snapshot(hostname: "Wave 4/6"), OwnId, Start.AddMinutes(30));
        Assert.Single(storage.ReadPlayers());
        storage.ClearAll();
        tracker.Reset();
        Assert.Empty(storage.ReadPlayers());
        Assert.Empty(storage.ReadAllEncounters());
    }

    [Theory]
    [InlineData("3/6", "回合[4/6]")]
    [InlineData("3/7", "波次[4/7]")]
    [InlineData("2/5", "Wave 3/5")]
    [InlineData("1/3", "wave (2/3)")]
    [InlineData("2/4", "Wave (3/4)")]
    [InlineData("1/2", "Wave 2/2")]
    public void MultiWaveCountsOnlyAfterHalf(string pending, string qualified)
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        Assert.False(tracker.Record(Snapshot(hostname: $"Wave {pending}"), OwnId, Start));
        Assert.False(tracker.Record(Snapshot(hostname: $"Wave {pending}"), OwnId, Start.AddHours(1)));
        var current = Assert.IsType<CurrentMatch>(tracker.Current);
        Assert.False(current.IsQualified);
        Assert.Equal(TeammateId, Assert.Single(current.Players).SteamId64);
        Assert.Empty(storage.ReadPlayers());
        AssertDatabaseCounts(0, 0);

        Assert.True(tracker.Record(Snapshot(hostname: qualified), OwnId, Start.AddHours(2)));
        var id = tracker.Current?.SessionId;
        Assert.NotNull(id);
        tracker.Record(Snapshot(hostname: qualified, name: "更新"), OwnId, Start.AddHours(3));
        Assert.Equal(id, tracker.Current?.SessionId);
        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal("更新", player.Nickname);
        Assert.Equal(1, player.MatchCount);
        AssertDatabaseCounts(1, 1);
    }

    [Theory]
    [InlineData("mission")]
    [InlineData("disconnect")]
    [InlineData("wave")]
    [InlineData("map")]
    [InlineData("server")]
    [InlineData("non-mvm")]
    [InlineData("announcement")]
    public void UnqualifiedTeammatesAreDiscardedOnBoundary(string boundary)
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.Record(Snapshot(hostname: "Wave 2/6"), OwnId, Start);
        var at = Start.AddMinutes(1);
        switch (boundary)
        {
            case "mission": tracker.MarkBoundary(startedMission: "new"); break;
            case "disconnect": tracker.MarkBoundary(); break;
            case "wave": tracker.Record(Snapshot(hostname: "Wave 1/5"), OwnId, at); break;
            case "map": tracker.Record(Snapshot(map: "mvm_decoy", hostname: "Wave 1/6"), OwnId, at); break;
            case "server": tracker.Record(Snapshot(address: "192.0.2.22:27015", hostname: "Wave 1/6"), OwnId, at); break;
            case "non-mvm": tracker.Record(Snapshot(map: "cp_process"), OwnId, at); break;
            case "announcement":
                Assert.False(tracker.MarkMissionAnnouncement());
                Assert.True(tracker.MarkMissionAnnouncement());
                break;
        }
        Assert.Empty(storage.ReadPlayers());
        AssertDatabaseCounts(0, 0);
        if (tracker.Current is { } current)
            Assert.Equal(at, current.StartedAt);
    }

    [Theory]
    [InlineData("Wave 1/1", "mvm_decoy", null, 20)]
    [InlineData("community_w666", "mvm_decoy", null, 20)]
    [InlineData("Wave 666", "mvm_decoy", null, 20)]
    [InlineData("community", "mvm_custom_666", null, 20)]
    [InlineData("community", "mvm_ghost_town", null, 20)]
    [InlineData("community", "mvm_decoy", "mvm_decoy_caliginous", 20)]
    [InlineData("官方服务器", "mvm_mannworks", null, 5)]
    [InlineData("sector 1666", "mvm_custom_v666", null, 5)]
    public void TimedQualificationUsesExactThreshold(string host, string map, string? mission, int minutes)
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.MarkBoundary(startedMission: mission);
        var snapshot = Snapshot(map: map, hostname: host);
        tracker.Record(snapshot, OwnId, Start);
        tracker.Record(snapshot, OwnId, Start.AddMinutes(minutes - 1));
        Assert.Equal(minutes == 20, tracker.Current?.IsW666);
        Assert.Empty(storage.ReadPlayers());
        AssertDatabaseCounts(0, 0);
        tracker.Record(snapshot, OwnId, Start.AddMinutes(minutes));
        Assert.True(tracker.Current?.IsQualified);
        Assert.Equal(1, Assert.Single(storage.ReadPlayers()).MatchCount);
    }

    [Theory]
    [InlineData("Wave 1/6")]
    [InlineData("Wave 1/1")]
    [InlineData("官方服务器")]
    public void CompletingPendingMatchQualifiesAllEncounteredTeammates(string host)
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        var snapshot = Snapshot(hostname: host);
        tracker.Record(snapshot, OwnId, Start);
        var nextPlayer = new StatusPlayer(TeammateId + 1, "后加入");
        tracker.Record(snapshot with { Players = [snapshot.Players[0], nextPlayer] }, OwnId, Start.AddMinutes(1));
        Assert.Equal(nextPlayer.SteamId64, Assert.Single(tracker.Current!.Players).SteamId64);
        Assert.True(tracker.MarkBoundary(completedMission: "mvm_mannworks_ironman", observedAt: Start.AddMinutes(2)));
        Assert.Null(tracker.Current);
        Assert.Equal(2, storage.ReadPlayers().Count);
        Assert.All(storage.ReadPlayers(), p => Assert.Equal(1, p.MatchCount));
        var encounter = Assert.Single(storage.ReadEncounters(TeammateId));
        Assert.Equal("mvm_mannworks_ironman", encounter.Mission);
        Assert.Equal("ironman", encounter.MissionDisplay);
        Assert.Equal(Start.AddMinutes(2), encounter.LastSeenAt);
        Assert.Equal(Start, storage.ReadPlayers().Single(p => p.SteamId64 == TeammateId).LastSeen);
        var restarted = new SessionTracker(OpenStorage());
        Assert.False(restarted.Record(Snapshot(hostname: "Wave 1/6"), OwnId, Start.AddMinutes(3)));
        Assert.False(restarted.Current?.IsQualified);
        AssertDatabaseCounts(1, 2);
    }

    [Fact]
    public void CompletedWithoutMissionNameQualifiesAndEmptyMatchDoesNot()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        var snapshot = Snapshot();
        tracker.Record(snapshot with { Players = [snapshot.Players[0]] }, OwnId, Start);
        Assert.False(tracker.MarkBoundary(completed: true));
        AssertDatabaseCounts(0, 0);
        tracker.Record(snapshot, OwnId, Start.AddMinutes(1));
        Assert.True(tracker.MarkBoundary(completed: true));
        AssertDatabaseCounts(1, 1);
    }

    [Fact]
    public void QualifiedMatchExtendsSessionAndCountsLateJoinerOnce()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        var snapshot = Snapshot(hostname: "Wave 4/6");
        tracker.Record(snapshot, OwnId, Start);
        var newRoster = snapshot with { Players = [.. snapshot.Players, new(TeammateId + 1, "后加入")] };
        tracker.Record(newRoster, OwnId, Start.AddMinutes(1));
        tracker.Record(newRoster, OwnId, Start.AddMinutes(2));
        Assert.All(storage.ReadPlayers(), p => Assert.Equal(1, p.MatchCount));
        Assert.Equal(Start.AddMinutes(2), Assert.Single(storage.ReadEncounters(TeammateId + 1)).LastSeenAt);
        AssertDatabaseCounts(1, 2);
    }

    private string DatabasePath => Path.Combine(_directory, "test.db");
    private StorageService OpenStorage() => new(DatabasePath);

    private void AssertSingleSessionAndMembership() => AssertDatabaseCounts(1, 1);

    private void AssertDatabaseCounts(long sessions, long memberships)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM sessions), (SELECT COUNT(*) FROM session_players);";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(sessions, reader.GetInt64(0));
        Assert.Equal(memberships, reader.GetInt64(1));
    }
    private static StatusSnapshot Snapshot(string map = "mvm_mannworks", string address = "192.0.2.20:27015",
        string name = "队友", string hostname = "主机") =>
        new(hostname, address, map, [new(OwnId, "自己"), new(TeammateId, name)]);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
