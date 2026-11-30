using Microsoft.Data.Sqlite;
using System.IO.Compression;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class RosterTests : IDisposable
{
    private const uint OwnAccountId = 1001;
    private const uint FriendAccountId = 1002;
    private const uint StrangerAccountId = 1003;
    private const long OwnId = SteamIdentity.BaseId + OwnAccountId;
    private const long FriendId = SteamIdentity.BaseId + FriendAccountId;
    private const long StrangerId = SteamIdentity.BaseId + StrangerAccountId;
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-roster-tests-").FullName;
    private string DatabasePath => Path.Combine(_directory, "teammates.db");

    [Fact]
    public void SteamFriendsReaderParsesLocalConfigExcludesSelfAndRefreshesOnChange()
    {
        var steamRoot = Path.Combine(_directory, "steam");
        var configDir = Path.Combine(steamRoot, "userdata", OwnAccountId.ToString(), "config");
        Directory.CreateDirectory(configDir);
        var localConfig = Path.Combine(configDir, "localconfig.vdf");

        File.WriteAllText(localConfig, $$"""
            "UserLocalConfigStore"
            {
                "friends"
                {
                    "PersonaName"   "Me"
                    "CommunityPreferences"
                    {
                        "parenthesize_nicknames" "0"
                    }
                    "{{OwnAccountId}}"
                    {
                        "name"      "Me"
                    }
                    "{{FriendAccountId}}"
                    {
                        "name"      "MvmBuddy"
                        "avatar"    "abc123"
                    }
                }
            }
            """);

        var reader = new SteamFriendsReader();
        var initial = reader.ReadFriends(steamRoot, OwnId);
        Assert.Equal([FriendId], initial.ToArray());
        Assert.DoesNotContain(OwnId, initial);

        // Update file with another friend and verify cache refreshes.
        File.WriteAllText(localConfig, $$"""
            "UserLocalConfigStore"
            {
                "friends"
                {
                    "PersonaName" "Me"
                    "{{FriendAccountId}}"
                    {
                        "name" "MvmBuddy"
                    }
                    "{{StrangerAccountId}}"
                    {
                        "name" "NewBuddy"
                    }
                }
            }
            """);
        File.SetLastWriteTimeUtc(localConfig, DateTime.UtcNow.AddSeconds(5));

        var updated = reader.ReadFriends(steamRoot, OwnId);
        Assert.Contains(FriendId, updated);
        Assert.Contains(StrangerId, updated);
        Assert.Equal(2, updated.Count);

        // Missing or malformed files degrade gracefully.
        Assert.Empty(reader.ReadFriends(Path.Combine(_directory, "missing-steam"), OwnId));
        var corrupt = Path.Combine(_directory, "corrupt.vdf");
        File.WriteAllText(corrupt, "\"UserLocalConfigStore\" { \"friends\" { \"unclosed\"");
        Assert.Empty(SteamFriendsReader.ReadFromLocalConfig(corrupt, OwnId));
    }

    [Fact]
    public void SteamFriendsAreHighlightedAcrossCurrentHistoryAndDailyViews()
    {
        var storage = new StorageService(DatabasePath);
        var tracker = new SessionTracker(storage);
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        IReadOnlySet<long> steamFriends = new HashSet<long> { FriendId };

        tracker.Record(MultiPlayerSnapshot("mvm_decoy", "Wave 1/6"), OwnId, now);
        var current = storage.ReadCurrentPlayers(tracker.Current!, steamFriends).ToDictionary(p => p.SteamId64);
        Assert.True(current[FriendId].IsFriend);
        Assert.False(current[StrangerId].IsFriend);
        Assert.Empty(storage.ReadPlayers(steamFriends));
        Assert.Empty(storage.ReadPlayersByDate(day, steamFriends).Players);

        tracker.Record(MultiPlayerSnapshot("mvm_decoy", "Wave 4/6"), OwnId, now.AddMinutes(5));
        var history = storage.ReadPlayers(steamFriends).ToDictionary(p => p.SteamId64);
        Assert.True(history[FriendId].IsFriend);
        Assert.False(history[StrangerId].IsFriend);

        var daily = storage.ReadPlayersByDate(day, steamFriends).Players.ToDictionary(p => p.SteamId64);
        Assert.True(daily[FriendId].IsFriend);
        Assert.False(daily[StrangerId].IsFriend);
    }

    [Fact]
    public void LegacySchemaMigratesInPlaceAndPreservesRosterAndRawMission()
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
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
                INSERT INTO players VALUES ($id, '旧队友', $at, $at, 1, 'mvm_decoy');
                INSERT INTO sessions VALUES (1, 'PORT', 'mvm_decoy', $at, $at, 'mvm_decoy_intermediate');
                INSERT INTO session_players VALUES (1, $id);
                """;
            command.Parameters.AddWithValue("$id", FriendId);
            command.Parameters.AddWithValue("$at", now.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        var migrated = new StorageService(DatabasePath);
        Assert.False(Assert.Single(migrated.ReadPlayers()).IsFriend);
        Assert.True(Assert.Single(migrated.ReadPlayers(new HashSet<long> { FriendId })).IsFriend);
        var encounter = Assert.Single(migrated.ReadEncounters(FriendId));
        Assert.Equal("mvm_decoy_intermediate", encounter.Mission);
        Assert.Equal("intermediate", encounter.MissionDisplay);
        Assert.Equal(1, Assert.Single(migrated.ReadPlayersByDate(DateOnly.FromDateTime(now.LocalDateTime)).Players).MatchCount);
    }

    [Fact]
    public void DateQueryClipsOvernightSessionsAndAggregatesMapsForTheSelectedDay()
    {
        var storage = new StorageService(DatabasePath);
        var tracker = new SessionTracker(storage);
        var start = new DateTimeOffset(new DateTime(2026, 1, 15, 23, 54, 0, DateTimeKind.Local));
        var day = DateOnly.FromDateTime(start.LocalDateTime);
        var midnight = start.AddMinutes(6);
        var nextDay = day.AddDays(1);

        tracker.MarkBoundary(startedMission: "mvm_decoy_intermediate");
        tracker.Record(Snapshot("mvm_decoy"), OwnId, start);
        tracker.Record(Snapshot("mvm_decoy"), OwnId, midnight);
        tracker.MarkBoundary(startedMission: "mvm_mannworks_ironman");
        tracker.Record(Snapshot("mvm_mannworks", "Wave 4/6"), OwnId, midnight.AddHours(13));
        tracker.Record(Snapshot("mvm_mannworks", "Wave 5/6"), OwnId, midnight.AddHours(14));
        tracker.MarkBoundary();
        tracker.Record(Snapshot("mvm_mannworks", "Wave 1/6"), OwnId, midnight.AddDays(1));

        Assert.Equal(new[] { nextDay, day }, storage.ReadRecordedDates());
        var previous = Assert.Single(storage.ReadPlayersByDate(day).Players);
        Assert.Equal(1, previous.MatchCount);
        Assert.Equal(start, previous.FirstSeen);
        Assert.Equal(midnight.AddMilliseconds(-1), previous.LastSeen);

        var today = storage.ReadPlayersByDate(nextDay);
        var teammate = Assert.Single(today.Players);
        Assert.Equal(midnight, teammate.FirstSeen);
        Assert.Equal(midnight.AddHours(14), teammate.LastSeen);
        Assert.Equal(2, teammate.MatchCount);
        Assert.Equal("mvm_mannworks / ironman · mvm_decoy / intermediate", teammate.MapSummary);
        Assert.Equal(new[] { "ironman", "intermediate" }, today.Encounters[FriendId].Select(e => e.MissionDisplay));
        Assert.Empty(storage.ReadPlayersByDate(nextDay.AddDays(1)).Players);
    }

    [Fact]
    public void DailyExportsIncludeDateSpecificColumnsSteamFriendBadgeAndFormattedMissions()
    {
        var storage = new StorageService(DatabasePath);
        var tracker = new SessionTracker(storage);
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        tracker.MarkBoundary(startedMission: "mvm_decoy_intermediate");
        tracker.Record(Snapshot("mvm_decoy", "Wave 4/6"), OwnId, now);
        var daily = storage.ReadPlayersByDate(day, new HashSet<long> { FriendId });

        var csvPath = Path.Combine(_directory, "daily.csv");
        CsvExporter.Write(csvPath, daily.Players, day);
        var csv = File.ReadAllText(csvPath);
        Assert.Contains("当天地图数,当天地图与任务,好友", csv);
        Assert.Contains("mvm_decoy / intermediate", csv);
        Assert.Contains(",是", csv);

        var xlsxPath = Path.Combine(_directory, "daily.xlsx");
        XlsxExporter.Write(xlsxPath, daily.Players, day);
        using var archive = ZipFile.OpenRead(xlsxPath);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = reader.ReadToEnd();
        Assert.Contains("当天地图数", xml);
        Assert.Contains("mvm_decoy / intermediate", xml);

        var htmlPath = Path.Combine(_directory, "daily.html");
        HtmlReportExporter.Write(htmlPath, daily.Players, daily.Encounters, day);
        var html = File.ReadAllText(htmlPath);
        Assert.Contains($"TF2 MvM 队友名录 · {day:yyyy-MM-dd}", html);
        Assert.Contains("当天地图与任务", html);
        Assert.Contains("class=\"friend-pill\"", html);
        Assert.Contains("title=\"intermediate\"><span class=\"difficulty diff-int\">INT</span>intermediate</td>", html);
    }

    private static StatusSnapshot Snapshot(string map, string host = "官方服务器") =>
        new(host, "192.0.2.20:27015", map, [new(OwnId, "自己"), new(FriendId, "队友")]);

    private static StatusSnapshot MultiPlayerSnapshot(string map, string host = "官方服务器") =>
        new(host, "192.0.2.20:27015", map, [new(OwnId, "自己"), new(FriendId, "好友队友"), new(StrangerId, "路人队友")]);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
