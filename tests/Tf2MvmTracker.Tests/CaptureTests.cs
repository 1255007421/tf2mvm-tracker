using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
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
            var record = new TeammateRecord(SteamIdentity.BaseId + 12, " =\"测试\",队友", now, now, 1, "mvm_decoy");
            CsvExporter.Write(path, [record]);
            Assert.True(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));
            var content = File.ReadAllText(path);
            Assert.Contains("\"' =\"\"测试\"\",队友\"", content);
            Assert.Contains("https://steamcommunity.com/profiles/76561197960265740", content);
            Assert.Equal("steam://url/SteamIDPage/76561197960265740", record.SteamUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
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
