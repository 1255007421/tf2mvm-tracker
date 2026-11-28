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
        var rconRoster = Assert.IsType<StatusSnapshot>(StatusParser.Parse(StatusParserTests.Roster));
        var logRoster = Assert.IsType<StatusSnapshot>(
            StatusParser.Parse(StatusParserTests.Roster.Replace("[U:1:9002]", "STEAM_0:0:4501")));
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
        tracker.Record(Snapshot(name: "新昵称"), OwnId, lastSeen);
        tracker.Record(Snapshot(name: "旧昵称"), OwnId, Start);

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
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[1/6]"), OwnId, Start.AddMinutes(5));
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[4/6]"), OwnId, Start.AddMinutes(45));
        tracker.Record(Snapshot(hostname: "[社区服] MvM-回合[6/6]"), OwnId, Start.AddMinutes(90));

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(1, player.MatchCount);
        Assert.Equal(Start.AddMinutes(90), player.LastSeen);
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
        Assert.Equal(2, Assert.Single(storage.ReadPlayers()).MatchCount);

        // Explicit boundary (mission completed/restarted or disconnect & rejoin same map) -> 3.
        tracker.MarkBoundary();
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[1/5]"), OwnId, Start.AddMinutes(12));
        Assert.Equal(3, Assert.Single(storage.ReadPlayers()).MatchCount);

        // Subsequent mission announcement on same map -> 4.
        Assert.False(tracker.MarkMissionAnnouncement());
        Assert.True(tracker.MarkMissionAnnouncement());
        tracker.Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[1/5]"), OwnId, Start.AddMinutes(15));
        Assert.Equal(4, Assert.Single(storage.ReadPlayers()).MatchCount);

        // App offline > 20 minutes then returning to same map -> 5.
        new SessionTracker(OpenStorage()).Record(Snapshot(map: "mvm_hbr_b5a", hostname: "[社区服] MvM-回合[1/5]"),
            OwnId, Start.AddMinutes(40));
        Assert.Equal(5, Assert.Single(storage.ReadPlayers()).MatchCount);
    }

    [Fact]
    public void NewMapNewServerAndGraceExpiryCreateNewSessions()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        tracker.Record(Snapshot(), OwnId, Start);
        tracker.Record(Snapshot(map: "mvm_decoy"), OwnId, Start.AddMinutes(1));
        tracker.Record(Snapshot(map: "mvm_decoy", address: "192.0.2.21:27015"), OwnId, Start.AddMinutes(2));
        new SessionTracker(OpenStorage()).Record(Snapshot(map: "mvm_decoy", address: "192.0.2.21:27015"), OwnId, Start.AddMinutes(23));
        tracker.MarkBoundary();
        tracker.Record(Snapshot(), OwnId, Start.AddMinutes(24));

        var player = Assert.Single(storage.ReadPlayers());
        Assert.Equal(5, player.MatchCount);
        Assert.Equal("mvm_mannworks", player.LastMap);
    }

    [Fact]
    public void SkipsUnknownIdentityAndNonMvmAndCountsReturnToMvm()
    {
        var storage = OpenStorage();
        var tracker = new SessionTracker(storage);
        Assert.False(tracker.Record(Snapshot(), null, Start));
        Assert.Empty(storage.ReadPlayers());
        tracker.Record(Snapshot(), OwnId, Start);
        Assert.False(tracker.Record(Snapshot(map: "cp_process", name: "忽略"), OwnId, Start.AddMinutes(1)));
        tracker.Record(Snapshot(), OwnId, Start.AddMinutes(2));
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
        tracker.Record(Snapshot(), OwnId, Start.AddMinutes(30));
        Assert.Single(storage.ReadPlayers());
        storage.ClearAll();
        tracker.Reset();
        Assert.Empty(storage.ReadPlayers());
        Assert.Empty(storage.ReadAllEncounters());
    }

    private string DatabasePath => Path.Combine(_directory, "test.db");
    private StorageService OpenStorage() => new(DatabasePath);

    private void AssertSingleSessionAndMembership()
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
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
    }
    private static StatusSnapshot Snapshot(string map = "mvm_mannworks", string address = "192.0.2.20:27015",
        string name = "队友", string hostname = "主机") =>
        new(hostname, address, map, [new(OwnId, "自己"), new(TeammateId, name)]);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
