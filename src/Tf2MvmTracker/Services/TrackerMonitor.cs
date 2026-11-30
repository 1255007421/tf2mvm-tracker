using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed record MonitorUpdate(string Game, string Rcon, string Detail, CurrentMatch? Match, long HistoryRevision);

internal sealed class TrackerMonitor(SessionTracker sessions, SteamPathDetector steam)
{
    private static readonly TimeSpan StartupRetryInterval = TimeSpan.FromSeconds(5);
    private const int MaxStartupRetries = 6;
    private int _lastGame;
    private long _historyRevision;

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
        var initial = true;
        var authRejected = false;
        var rconConnected = false;
        var startupRetriesRemaining = 0;
        var boundary = 0;
        var requestBoundary = 0;
        var pendingGame = 0;
        var schedule = new StatusSchedule();
        Task<string>? pendingRcon = null;
        MonitorUpdate? lastReported = null;
        var observations = new Queue<(ConsoleObservation Observation, DateTimeOffset At)>();

        void ScheduleEventRcon(DateTimeOffset now)
        {
            if (rconConfigured && !authRejected)
                schedule.ScheduleEvent(now);
        }

        void InvalidateMatch()
        {
            boundary++;
            schedule.LeaveMatch();
        }

        void Record(StatusSnapshot snapshot, DateTimeOffset at, ref string detail)
        {
            var ownId = config.SteamIdOverride ?? steam.DetectSteamId(detected.SteamPath);
            if (ownId is null && snapshot.IsMvm)
                detail = "未识别当前 Steam 账号。请登录 Steam 或在配置中填写本人 SteamID64。";
            if (sessions.Record(snapshot, ownId, at))
                _historyRevision++;
            if (snapshot.IsMvm)
                schedule.EnterMatch(at);
            else
                InvalidateMatch();
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var game = FindGame(tfPath);
                var detail = "";

                if (initial || game != _lastGame)
                {
                    if (_lastGame != 0 && _lastGame != game)
                    {
                        observations.Enqueue((new(ConsoleEventKind.Disconnected), now));
                        InvalidateMatch();
                    }

                    initial = false;
                    authRejected = false;
                    rconConnected = false;
                    schedule.Reset();
                    startupRetriesRemaining = game != 0 && rconConfigured ? MaxStartupRetries : 0;
                    if (rconConfigured)
                    {
                        rconState = game == 0 ? "等待 TF2" : "正在连接";
                        if (game != 0)
                            schedule.ScheduleRetry(now);
                    }
                    _lastGame = game;
                }

                if (log is not null)
                {
                    try
                    {
                        var poll = log.PollWithEvents(now);
                        if (game != 0)
                            foreach (var observation in poll.Observations)
                                observations.Enqueue((observation, now));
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

                try
                {
                    while (observations.TryPeek(out var entry))
                    {
                        var (observation, at) = entry;
                        if (observation.Snapshot is { } snapshot)
                            Record(snapshot, at, ref detail);
                        else
                            switch (observation.Kind)
                            {
                                case ConsoleEventKind.Disconnected:
                                    sessions.MarkBoundary();
                                    InvalidateMatch();
                                    schedule.Reset();
                                    startupRetriesRemaining = 0;
                                    break;
                                case ConsoleEventKind.MapLoaded:
                                case ConsoleEventKind.MissionChanged:
                                    if (sessions.MarkBoundary(observation.CompletedMission, observation.StartedMission,
                                            at, observation.Completed))
                                        _historyRevision++;
                                    InvalidateMatch();
                                    ScheduleEventRcon(now);
                                    break;
                                case ConsoleEventKind.MissionAnnouncement:
                                    if (sessions.MarkMissionAnnouncement())
                                    {
                                        InvalidateMatch();
                                        ScheduleEventRcon(now);
                                    }
                                    break;
                                case ConsoleEventKind.RosterChanged:
                                case ConsoleEventKind.WaveChanged:
                                    ScheduleEventRcon(now);
                                    break;
                            }
                        observations.Dequeue();
                    }
                }
                catch (SqliteException)
                {
                    detail = "暂时无法写入本地数据库。";
                }

                if (pendingRcon is { IsCompleted: true })
                {
                    var isCurrentGame = pendingGame == game;
                    var isCurrentMatch = isCurrentGame && requestBoundary == boundary;
                    try
                    {
                        var result = await pendingRcon;
                        if (isCurrentGame)
                        {
                            rconConnected = true;
                            startupRetriesRemaining = 0;
                            rconState = "已连接 · 等待更新";
                        }
                        if (isCurrentMatch && StatusParser.Parse(result) is { } snapshot)
                        {
                            rconState = "已连接 · 名单已更新";
                            observations.Enqueue((new(Snapshot: snapshot), now));
                            if (!snapshot.IsMvm)
                                schedule.LeaveMatch();
                        }
                        else if (isCurrentMatch && result.Contains("Not connected to", StringComparison.OrdinalIgnoreCase))
                        {
                            observations.Enqueue((new(ConsoleEventKind.Disconnected), now));
                            schedule.LeaveMatch();
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        if (isCurrentGame)
                        {
                            authRejected = true;
                            startupRetriesRemaining = 0;
                            schedule.Reset();
                            rconState = "认证失败";
                        }
                    }
                    catch (Exception ex) when (IsRconFailure(ex))
                    {
                        if (isCurrentMatch)
                        {
                            rconState = "未响应 · 等待更新";
                            if (!rconConnected && startupRetriesRemaining > 0 && !schedule.HasScheduledEvent)
                            {
                                startupRetriesRemaining--;
                                schedule.ScheduleRetry(now + StartupRetryInterval);
                            }
                        }
                    }
                    finally
                    {
                        pendingRcon = null;
                    }
                }

                var match = sessions.Current;
                var canRequest = game != 0 && rconConfigured && !authRejected && pendingRcon is null && observations.Count == 0;
                if (schedule.TryRequest(now, canRequest, match is not null))
                {
                    pendingGame = game;
                    requestBoundary = boundary;
                    pendingRcon = rcon.ReadStatusAsync(config.RconPort, password, token);
                }

                var update = new MonitorUpdate(game == 0 ? "未运行" : "运行中", rconState, detail,
                    game == 0 ? null : match, _historyRevision);
                if (update != lastReported)
                {
                    progress.Report(update);
                    lastReported = update;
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

    internal sealed class StatusSchedule
    {
        private static readonly TimeSpan EventDebounce = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan MaxEventDelay = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(45);
        private DateTimeOffset? _eventDue;
        private DateTimeOffset? _eventDeadline;
        private DateTimeOffset? _heartbeatDue;

        public bool HasScheduledEvent => _eventDue.HasValue;

        public void ScheduleEvent(DateTimeOffset now)
        {
            _eventDeadline ??= now + MaxEventDelay;
            var candidate = now + EventDebounce;
            _eventDue = candidate < _eventDeadline.Value ? candidate : _eventDeadline;
        }

        public void ScheduleRetry(DateTimeOffset due) => _eventDue = due;
        public void EnterMatch(DateTimeOffset now) => _heartbeatDue ??= now + HeartbeatInterval;
        public void LeaveMatch() => _heartbeatDue = null;

        public bool TryRequest(DateTimeOffset now, bool canRequest, bool inMatch)
        {
            if (!canRequest || !(_eventDue <= now || (inMatch && _heartbeatDue <= now)))
                return false;
            Reset();
            if (inMatch)
                EnterMatch(now);
            return true;
        }

        public void Reset()
        {
            _eventDue = null;
            _eventDeadline = null;
            LeaveMatch();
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
