using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed record MonitorUpdate(
    string Game, string Rcon, string Map, string Detail, IReadOnlyList<TeammateRecord>? Players);

internal sealed class TrackerMonitor(StorageService storage, SessionTracker sessions, SteamPathDetector steam)
{
    private static readonly TimeSpan EventDebounce = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxEventDelay = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan StartupRetryInterval = TimeSpan.FromSeconds(5);
    private const int MaxStartupRetries = 6;

    public Task RunAsync(AppConfig config, IProgress<MonitorUpdate> progress, CancellationToken token) =>
        Task.Run(() => MonitorAsync(config, progress, token), token);

    private async Task MonitorAsync(AppConfig config, IProgress<MonitorUpdate> progress, CancellationToken token)
    {
        var detected = steam.Detect();
        var tfPath = string.IsNullOrWhiteSpace(config.TfPath) ? detected.TfPath : config.TfPath;
        var log = tfPath is null ? null : new ConsoleLogWatcher(Path.Combine(tfPath, "console.log"));
        var rcon = new SourceRconClient();
        var password = "";
        var rconState = "未启用";
        if (config.EnableRcon)
        {
            try
            {
                password = ConfigStore.ReadPassword(config);
                rconState = password.Length == 0 || config.RconPort is < 1 or > 65535 ? "配置不完整" : "等待 TF2";
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                rconState = "密码无法读取";
            }
        }

        var rconConfigured = rconState == "等待 TF2";
        var lastGame = 0;
        var pendingGame = 0;
        var authRejected = false;
        var rconConnected = false;
        var startupRetriesRemaining = 0;
        DateTimeOffset? rconDueAt = null;
        DateTimeOffset? rconDeadline = null;
        var map = "";
        Task<string>? pendingRcon = null;
        MonitorUpdate? lastReported = null;

        void ScheduleEventRcon(DateTimeOffset now)
        {
            if (!rconConfigured || authRejected)
                return;
            rconDeadline ??= now + MaxEventDelay;
            var candidate = now + EventDebounce;
            rconDueAt = candidate < rconDeadline.Value ? candidate : rconDeadline.Value;
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var game = FindGame(tfPath);
                var detail = "";
                var snapshots = new List<StatusSnapshot>();

                if (game != lastGame)
                {
                    sessions.MarkBoundary();
                    map = "";
                    authRejected = false;
                    rconConnected = false;
                    rconDueAt = null;
                    rconDeadline = null;
                    startupRetriesRemaining = game != 0 && rconConfigured ? MaxStartupRetries : 0;
                    if (rconConfigured)
                    {
                        rconState = game == 0 ? "等待 TF2" : "正在连接";
                        if (game != 0)
                            rconDueAt = now;
                    }

                    lastGame = game;
                }

                if (log is not null)
                {
                    try
                    {
                        var poll = log.PollWithEvents(now);
                        if (game != 0)
                        {
                            snapshots.AddRange(poll.Snapshots);
                            var events = poll.Events;
                            if (events != ConsoleEventKind.None)
                            {
                                var hasEnter = (events & (ConsoleEventKind.MapLoaded | ConsoleEventKind.MissionChanged | ConsoleEventKind.RosterChanged)) != 0;
                                if (events.HasFlag(ConsoleEventKind.Disconnected) && !hasEnter)
                                {
                                    sessions.MarkBoundary();
                                    map = "";
                                    rconDueAt = null;
                                    rconDeadline = null;
                                }

                                if (events.HasFlag(ConsoleEventKind.MapLoaded) || events.HasFlag(ConsoleEventKind.MissionChanged))
                                {
                                    sessions.MarkBoundary(poll.CompletedMission, poll.StartedMission);
                                    ScheduleEventRcon(now);
                                }

                                if (events.HasFlag(ConsoleEventKind.MissionAnnouncement) && sessions.MarkMissionAnnouncement())
                                {
                                    ScheduleEventRcon(now);
                                }

                                if (events.HasFlag(ConsoleEventKind.RosterChanged))
                                {
                                    ScheduleEventRcon(now);
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        detail = "暂时无法读取 TF2 控制台日志。";
                    }
                }
                else
                {
                    detail = "选择 TF2 的 tf 文件夹后可启用事件自动触发与热键记录。";
                }

                if (pendingRcon is { IsCompleted: true })
                {
                    var isCurrentGame = pendingGame == game;
                    try
                    {
                        var text = await pendingRcon;
                        if (isCurrentGame)
                        {
                            rconConnected = true;
                            startupRetriesRemaining = 0;
                            var snapshot = StatusParser.Parse(text);
                            rconState = snapshot is null ? "已连接 · 事件待命" : "已连接 · 事件触发";
                            if (snapshot is not null)
                                snapshots.Insert(0, snapshot);
                            else if (text.Contains("Not connected to", StringComparison.OrdinalIgnoreCase))
                            {
                                map = "";
                                sessions.MarkBoundary();
                            }
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        if (isCurrentGame)
                        {
                            authRejected = true;
                            startupRetriesRemaining = 0;
                            rconDueAt = null;
                            rconDeadline = null;
                            rconState = "认证失败";
                        }
                    }
                    catch (Exception ex) when (IsRconFailure(ex))
                    {
                        if (isCurrentGame)
                        {
                            rconState = "未响应 · 等待事件";
                            if (!rconConnected && startupRetriesRemaining > 0 && rconDueAt is null)
                            {
                                startupRetriesRemaining--;
                                rconDueAt = now + StartupRetryInterval;
                            }
                        }
                    }
                    finally
                    {
                        pendingRcon = null;
                    }
                }

                if (game != 0 && rconConfigured && !authRejected && pendingRcon is null &&
                    rconDueAt is { } due && now >= due)
                {
                    rconDueAt = null;
                    rconDeadline = null;
                    pendingGame = game;
                    pendingRcon = rcon.ReadStatusAsync(config.RconPort, password, token);
                }

                IReadOnlyList<TeammateRecord>? players = null;
                if (snapshots.Count > 0)
                {
                    var ownId = config.SteamIdOverride ?? steam.DetectSteamId(detected.SteamPath);
                    if (ownId is null)
                        detail = "未识别当前 Steam 账号。请登录 Steam 或在配置中填写本人 SteamID64。";
                    try
                    {
                        var changed = false;
                        foreach (var snapshot in snapshots)
                        {
                            map = snapshot.IsMvm ? snapshot.Map : "";
                            changed |= sessions.Record(snapshot, ownId, now);
                        }

                        if (changed)
                            players = storage.ReadPlayers();
                    }
                    catch (SqliteException)
                    {
                        detail = "暂时无法写入本地数据库。";
                    }
                }

                var update = new MonitorUpdate(game == 0 ? "未运行" : "运行中", rconState, map, detail, players);
                if (update != lastReported)
                {
                    progress.Report(update);
                    lastReported = update with { Players = null };
                }

                await Task.Delay(500, token);
            }
        }
        finally
        {
            if (pendingRcon is not null)
            {
                try { await pendingRcon; }
                catch (Exception ex) when (ex is OperationCanceledException or UnauthorizedAccessException || IsRconFailure(ex)) { }
            }
        }
    }

    private static bool IsRconFailure(Exception ex) =>
        ex is SocketException or IOException or InvalidDataException or TimeoutException;

    private static int FindGame(string? tfPath)
    {
        var tfRoot = tfPath is null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(tfPath));
        foreach (var name in new[] { "tf_win64", "hl2" })
        {
            var id = 0;
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (name == "tf_win64" || (tfRoot is not null &&
                            string.Equals(Path.GetDirectoryName(process.MainModule?.FileName), tfRoot,
                                StringComparison.OrdinalIgnoreCase)))
                            id = process.Id;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
                }
            }

            if (id != 0)
                return id;
        }

        return 0;
    }
}
