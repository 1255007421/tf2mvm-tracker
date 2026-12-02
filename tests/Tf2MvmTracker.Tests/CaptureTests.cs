using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class CaptureTests
{
    [Fact]
    public async Task RconJoinsFramesBeforeDecodingUtf8AndUsesOnlyStatusCommand()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var client = new SourceRconClient().ReadStatusAsync(port, "test-password", token);

        using var accepted = await listener.AcceptTcpClientAsync(token);
        using var stream = accepted.GetStream();
        var auth = await ReadFrameAsync(stream, token);
        Assert.Equal(3, auth.Type);
        Assert.Equal("test-password", Encoding.UTF8.GetString(auth.Body));
        await stream.WriteAsync(Frame(auth.Id, 0, []), token);
        await stream.WriteAsync(Frame(auth.Id, 2, []), token);

        var status = await ReadFrameAsync(stream, token);
        var marker = await ReadFrameAsync(stream, token);
        Assert.Equal(2, status.Type);
        Assert.Equal("status", Encoding.UTF8.GetString(status.Body));
        Assert.Equal(0, marker.Type);
        Assert.NotEqual(status.Id, marker.Id);
        var body = Encoding.UTF8.GetBytes(StatusParserTests.Roster);
        var split = Array.IndexOf(body, (byte)0xe6) + 1;
        Assert.True(split > 0);
        var first = Frame(status.Id, 0, body[..split]);
        await stream.WriteAsync(first.AsMemory(0, 2), token);
        await stream.WriteAsync(first.AsMemory(2), token);
        await stream.WriteAsync(Frame(status.Id, 0, body[split..]), token);
        await stream.WriteAsync(Frame(marker.Id, 0, []), token);

        Assert.Equal(StatusParserTests.Roster, await client);
    }

    [Fact]
    public void LogIgnoresHistoryAndHandlesSplitUtf8AndReplacement()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-log-").FullName;
        try
        {
            var path = Path.Combine(directory, "console.log");
            File.WriteAllText(path, StatusParserTests.Roster + "\n");
            var watcher = new ConsoleLogWatcher(path);
            var now = DateTimeOffset.UtcNow;
            Assert.Empty(watcher.Poll(now));

            var bytes = Encoding.UTF8.GetBytes(StatusParserTests.Roster + "\n");
            var split = Array.FindIndex(bytes, value => value >= 0x80) + 1;
            using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                writer.Write(bytes.AsSpan(0, split));
                writer.Flush();
                Assert.Empty(watcher.Poll(now));
                writer.Write(bytes.AsSpan(split));
                writer.Flush();
                Assert.Equal("测试服务器", Assert.Single(watcher.Poll(now.AddMilliseconds(500))).Hostname);
            }

            var different = StatusParserTests.Roster.Replace("mvm_mannworks", "mvm_decoy").Replace("#end", "");
            File.WriteAllText(path, different);
            Assert.Empty(watcher.Poll(now.AddSeconds(1)));
            Assert.Equal("mvm_decoy", Assert.Single(watcher.Poll(now.AddSeconds(2))).Map);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CsvIncludesBomEscapesQuotesAndProtectsSpreadsheetCells()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-csv-").FullName;
        try
        {
            var path = Path.Combine(directory, "test.csv");
            var now = DateTimeOffset.UtcNow;
            var record = new TeammateRecord(SteamIdentity.BaseId + 12, " =\"测试\",队友", now, now, 1, "mvm_decoy", true);
            CsvExporter.Write(path, [record]);
            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
            var content = File.ReadAllText(path);
            Assert.Contains("\"' =\"\"测试\"\",队友\"", content);
            Assert.Contains(",地图数,最近地图,好友", content);
            Assert.Contains("\"mvm_decoy\",是", content);
            Assert.Contains(now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), content);
            Assert.Contains("https://steamcommunity.com/profiles/76561197960265740", content);
            Assert.Equal("steam://url/SteamIDPage/76561197960265740", record.SteamUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HtmlReportEscapesMarkupIncludesStatsAndHandlesEmptyList()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-html-").FullName;
        try
        {
            var path = Path.Combine(directory, "report.html");
            var now = DateTimeOffset.Parse("2026-11-28T12:30:05+08:00");
            var record = new TeammateRecord(SteamIdentity.BaseId + 12, "<script>alert(\"x\")</script>", now, now, 3, "mvm_decoy", true);
            var encounters = new Dictionary<long, IReadOnlyList<TeammateEncounter>>
            {
                [record.SteamId64] = [new TeammateEncounter(1, "mvm_decoy", "mvm_decoy_norm", "测试服", now, now.AddMinutes(12))]
            };
            HtmlReportExporter.Write(path, [record], encounters);
            var html = File.ReadAllText(path);
            Assert.DoesNotContain("<script>alert", html);
            Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;", html);
            Assert.Contains("https://steamcommunity.com/profiles/76561197960265740", html);
            Assert.Contains("steam://url/SteamIDPage/76561197960265740", html);
            Assert.Contains("mvm_decoy", html);
            Assert.Contains("title=\"norm\"><span class=\"difficulty diff-norm\">NORM</span>norm</td>", html);
            Assert.DoesNotContain("mvm_decoy_norm", html);
            Assert.Contains("★ 好友", html);
            Assert.Contains("data-more=", html);

            var emptyPath = Path.Combine(directory, "empty.html");
            HtmlReportExporter.Write(emptyPath, []);
            Assert.Contains("当前没有可显示的队友记录", File.ReadAllText(emptyPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void XlsxExportCreatesValidStyledWorkbookWithTextSteamIdAndHyperlinks()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-xlsx-").FullName;
        try
        {
            var path = Path.Combine(directory, "roster.xlsx");
            var now = DateTimeOffset.Parse("2026-11-28T12:30:05+08:00");
            var record = new TeammateRecord(SteamIdentity.BaseId + 12, "=SUM(A1:A2)\u0001队友", now, now, 4, "mvm_mannworks", true);
            XlsxExporter.Write(path, [record]);

            using var zip = ZipFile.OpenRead(path);
            string ReadXml(string name)
            {
                using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }

            var sheetXml = ReadXml("xl/worksheets/sheet1.xml");
            var relsXml = ReadXml("xl/worksheets/_rels/sheet1.xml.rels");
            var stylesXml = ReadXml("xl/styles.xml");

            var sheetDoc = XDocument.Parse(sheetXml);
            var relsDoc = XDocument.Parse(relsXml);
            _ = XDocument.Parse(stylesXml);

            Assert.Contains("encoding=\"utf-8\"", sheetXml);
            Assert.Contains("'=SUM(A1:A2)队友", sheetXml);
            Assert.Contains("76561197960265740", sheetXml);
            Assert.Contains("好友", sheetXml);
            Assert.Contains("A3:H4", sheetXml);
            Assert.Equal("是", sheetDoc.Descendants().Single(e => (string?)e.Attribute("r") == "H4").Value);
            Assert.Contains("https://steamcommunity.com/profiles/76561197960265740", relsXml);
            Assert.NotNull(sheetDoc.Root!.Descendants().FirstOrDefault(e => e.Name.LocalName == "hyperlink"));
            Assert.NotNull(relsDoc.Root!.Descendants().FirstOrDefault(e => e.Name.LocalName == "Relationship"));

            var emptyPath = Path.Combine(directory, "empty.xlsx");
            XlsxExporter.Write(emptyPath, []);
            using var emptyZip = ZipFile.OpenRead(emptyPath);
            using var sr = new StreamReader(emptyZip.GetEntry("xl/worksheets/sheet1.xml")!.Open(), Encoding.UTF8);
            _ = XDocument.Parse(sr.ReadToEnd());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LogWatcherClassifiesJoinLeaveMapMissionAndIgnoresChat()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-events-").FullName;
        try
        {
            var path = Path.Combine(directory, "console.log");
            File.WriteAllText(path, "");
            var watcher = new ConsoleLogWatcher(path);
            var now = DateTimeOffset.UtcNow;
            Assert.Equal(ConsoleEventKind.None, watcher.PollWithEvents(now).Events);

            void Append(string line) => File.AppendAllText(path, line + "\n");

            Append("PlayerA connected");
            Assert.Equal(ConsoleEventKind.RosterChanged, watcher.PollWithEvents(now.AddSeconds(1)).Events);

            Append("玩家测试员 <STEAM_0:1:12345><IP:192.0.2.1> 加入了游戏");
            Assert.Equal(ConsoleEventKind.RosterChanged, watcher.PollWithEvents(now.AddSeconds(2)).Events);

            Append("玩家测试员 <STEAM_0:1:12345><IP:192.0.2.1>断开了连接 理由: (Disconnect by user.)");
            Assert.Equal(ConsoleEventKind.RosterChanged, watcher.PollWithEvents(now.AddSeconds(3)).Events);

            Append("PlayerA left the game (Disconnect by user.)");
            Assert.Equal(ConsoleEventKind.RosterChanged, watcher.PollWithEvents(now.AddSeconds(4)).Events);

            Append("Map: mvm_gd_caster2");
            Assert.Equal(ConsoleEventKind.MapLoaded, watcher.PollWithEvents(now.AddSeconds(5)).Events);

            Append("Client reached server_spawn.");
            Assert.Equal(ConsoleEventKind.MapLoaded, watcher.PollWithEvents(now.AddSeconds(6)).Events);

            Append("> mvm_gd_caster2_1_norm_melting_point Completed. Restarting Mission...");
            var completedPoll = watcher.PollWithEvents(now.AddSeconds(7));
            Assert.Equal(ConsoleEventKind.MissionChanged, completedPoll.Events);
            Assert.Equal("mvm_gd_caster2_1_norm_melting_point", completedPoll.CompletedMission);

            Append("Changing mission to mvm_decoy_intermediate.pop");
            var startedPoll = watcher.PollWithEvents(now.AddSeconds(7.5));
            Assert.Equal(ConsoleEventKind.MissionChanged, startedPoll.Events);
            Assert.Equal("mvm_decoy_intermediate", startedPoll.StartedMission);

            Append("[MR] 当前任务平均评分：3.6/5.0（9 人评分）");
            Assert.Equal(ConsoleEventKind.MissionAnnouncement, watcher.PollWithEvents(now.AddSeconds(8)).Events);

            Append("Map: cp_badlands");
            Assert.Equal(ConsoleEventKind.Disconnected, watcher.PollWithEvents(now.AddSeconds(9)).Events);

            Append("Disconnect: Kicked by console.");
            Assert.Equal(ConsoleEventKind.Disconnected, watcher.PollWithEvents(now.AddSeconds(10)).Events);

            // Player chat must never spoof join/leave/mission events.
            Append("Troll :  PlayerA connected");
            Append("Troll :  Completed. Restarting Mission...");
            Append("Troll :  MVM Wave Complete");
            Assert.Equal(ConsoleEventKind.None, watcher.PollWithEvents(now.AddSeconds(11)).Events);

            Append("MVM Wave Complete");
            Assert.Equal(ConsoleEventKind.WaveChanged, watcher.PollWithEvents(now.AddSeconds(12)).Events);
            Append("Completed. Restarting Mission...");
            var completion = Assert.Single(watcher.PollWithEvents(now.AddSeconds(13)).Observations);
            Assert.True(completion.Completed);
            Assert.Null(completion.CompletedMission);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LogPreservesSnapshotCompletionAnnouncementsAndDisconnectOrder()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-ordered-log-").FullName;
        try
        {
            var path = Path.Combine(directory, "console.log");
            File.WriteAllText(path, "");
            var watcher = new ConsoleLogWatcher(path);
            var now = DateTimeOffset.UtcNow;
            watcher.PollWithEvents(now);
            File.AppendAllText(path, StatusParserTests.Roster.Replace("map     :", "Map:") +
                "\nCompleted. Restarting Mission...\n[MR] 当前任务平均评分\n[MR] 当前任务平均评分\nDisconnect: left\n");
            var poll = watcher.PollWithEvents(now.AddSeconds(1));
            Assert.Collection(poll.Observations,
                item => Assert.NotNull(item.Snapshot),
                item => Assert.True(item.Completed),
                item => Assert.Equal(ConsoleEventKind.MissionAnnouncement, item.Kind),
                item => Assert.Equal(ConsoleEventKind.MissionAnnouncement, item.Kind),
                item => Assert.Equal(ConsoleEventKind.Disconnected, item.Kind));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Map:")]
    [InlineData("map:")]
    public void LogDistinguishesLateStatusMapFromStandaloneMapLoad(string mapField)
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-status-map-").FullName;
        try
        {
            var path = Path.Combine(directory, "console.log");
            File.WriteAllText(path, "");
            var watcher = new ConsoleLogWatcher(path);
            var now = DateTimeOffset.UtcNow;
            watcher.PollWithEvents(now);
            File.AppendAllText(path, $"""
                hostname: MvM
                # userid name uniqueid connected ping loss state
                # 12 "自己" [U:1:9001] 05:10 28 0 active
                Map: mvm_mannworks at: 0 x, 0 y, 0 z
                # 240 "新队友" [U:1:9002] 05:40 23 0 active
                {mapField} mvm_decoy
                """ + "\n");

            Assert.Collection(watcher.PollWithEvents(now.AddSeconds(1)).Observations,
                item =>
                {
                    Assert.Equal("mvm_mannworks", item.Snapshot?.Map);
                    Assert.Equal(2, item.Snapshot!.Players.Count);
                },
                item => Assert.Equal(ConsoleEventKind.MapLoaded, item.Kind));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RconHeartbeatSharesEventScheduleAndStopsOutsideMatch()
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = new TrackerMonitor.StatusSchedule();
        Assert.False(schedule.TryRequest(now.AddHours(1), canRequest: true, inMatch: false));
        schedule.EnterMatch(now);
        Assert.False(schedule.TryRequest(now.AddSeconds(44), canRequest: true, inMatch: true));
        schedule.ScheduleEvent(now.AddSeconds(44));
        Assert.False(schedule.TryRequest(now.AddSeconds(45), canRequest: false, inMatch: true));
        Assert.True(schedule.TryRequest(now.AddSeconds(45), canRequest: true, inMatch: true));
        Assert.False(schedule.TryRequest(now.AddSeconds(47), canRequest: true, inMatch: true));
        Assert.True(schedule.TryRequest(now.AddSeconds(90), canRequest: true, inMatch: true));
        schedule.LeaveMatch();
        Assert.False(schedule.TryRequest(now.AddMinutes(5), canRequest: true, inMatch: false));
        schedule.ScheduleEvent(now.AddMinutes(5));
        Assert.True(schedule.TryRequest(now.AddMinutes(5).AddSeconds(3), canRequest: true, inMatch: false));
        Assert.False(schedule.TryRequest(now.AddMinutes(6), canRequest: true, inMatch: false));
    }

    [Fact]
    public void RconContinuousEventsCannotDelayStatusPastDebounceDeadline()
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = new TrackerMonitor.StatusSchedule();
        schedule.ScheduleEvent(now);
        schedule.ScheduleEvent(now.AddSeconds(2));
        schedule.ScheduleEvent(now.AddSeconds(4));
        Assert.False(schedule.TryRequest(now.AddSeconds(5), canRequest: true, inMatch: false));
        Assert.True(schedule.TryRequest(now.AddSeconds(6), canRequest: true, inMatch: false));
        Assert.False(schedule.TryRequest(now.AddSeconds(7), canRequest: true, inMatch: false));
    }

    private static async Task<(int Id, int Type, byte[] Body)> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var frame = new byte[length];
        await stream.ReadExactlyAsync(frame, token);
        return (BinaryPrimitives.ReadInt32LittleEndian(frame), BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4)), frame[8..^2]);
    }

    private static byte[] Frame(int id, int type, byte[] body)
    {
        var frame = new byte[body.Length + 14];
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - 4);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), id);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), type);
        body.CopyTo(frame, 12);
        return frame;
    }
}
