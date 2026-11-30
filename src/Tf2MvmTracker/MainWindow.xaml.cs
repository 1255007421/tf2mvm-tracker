using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;
using Tf2MvmTracker.Views;

namespace Tf2MvmTracker;

public partial class MainWindow : Window
{
    private readonly ConfigStore _configStore;
    private readonly StorageService _storage;
    private readonly SessionTracker _sessions;
    private readonly TrackerMonitor _monitor;
    private readonly SteamPathDetector _steam = new();
    private readonly SteamFriendsReader _steamFriends = new();
    private readonly TrayIconHost? _tray;
    private SteamEnvironment _detectedSteam = new(null, null, null);
    private AppConfig _config = new();
    private CancellationTokenSource? _monitorStop;
    private Task? _monitorTask;
    private bool _quitting;

    internal MainWindow(ConfigStore configStore, StorageService storage)
    {
        InitializeComponent();
        WindowTheme.Apply(this);
        FitToWorkArea();
        _configStore = configStore;
        _storage = storage;
        _sessions = new SessionTracker(storage);
        _monitor = new TrackerMonitor(_sessions, _steam);
        _detectedSteam = _steam.Detect();
        InitializeRoster();

        try { _tray = new TrayIconHost(Title, RestoreWindow, () => _ = QuitAsync()); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetDetail("暂时无法初始化系统托盘。", isWarning: true);
        }
    }

    private void FitToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && Width > workArea.Width - 24)
            Width = Math.Max(MinWidth, workArea.Width - 24);
        if (workArea.Height > 0 && Height > workArea.Height - 24)
            Height = Math.Max(MinHeight, workArea.Height - 24);
    }

    internal void Start(bool minimized)
    {
        try { _config = _configStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Show();
            ShowError("无法读取原有设置。可在配置向导重新保存。", ex);
        }

        if (!minimized || !_config.SetupCompleted || _tray?.IsRegistered != true)
            Show();
        Dispatcher.BeginInvoke(new Action(() => _ = InitializeSettingsAsync()));
    }

    private async Task InitializeSettingsAsync()
    {
        if (!_config.SetupCompleted)
            ShowSetup();
        _detectedSteam = _steam.Detect();
        RefreshPage();
        if (!_quitting)
            await RestartMonitorAsync();
    }

    private async void OpenSetup(object sender, RoutedEventArgs e)
    {
        if (ShowSetup() && !_quitting)
        {
            _detectedSteam = _steam.Detect();
            RefreshPage();
            await RestartMonitorAsync();
        }
    }

    private bool ShowSetup()
    {
        var wizard = new SetupWizardWindow(_config, _steam.Detect(), _configStore) { Owner = this };
        if (wizard.ShowDialog() != true)
            return false;
        _config = wizard.SavedConfig;
        return true;
    }

    private async Task RestartMonitorAsync()
    {
        SetupButton.IsEnabled = false;
        try { await StopMonitorAsync(); }
        finally { SetupButton.IsEnabled = !_quitting; }
        if (_quitting)
            return;
        var stop = new CancellationTokenSource();
        _monitorStop = stop;
        var progress = new Progress<MonitorUpdate>(update =>
        {
            if (_monitorStop != stop || _quitting)
                return;
            ApplyStatusUpdate(update);
            ApplyRosterUpdate(update);
        });
        _monitorTask = _monitor.RunAsync(_config, progress, stop.Token);
        _ = ReportMonitorFailureAsync(_monitorTask, stop);
    }

    private void ApplyStatusUpdate(MonitorUpdate update)
    {
        GameText.Text = $"TF2 · {update.Game}";
        GameDot.Fill = BrushResource(update.Game == "运行中" ? "Success" : "NeutralDot");

        RconText.Text = $"RCON · {update.Rcon}";
        RconDot.Fill = BrushResource(update.Rcon switch
        {
            var state when state.StartsWith("已连接", StringComparison.Ordinal) => "Success",
            "未启用" => "NeutralDot",
            "认证失败" or "配置不完整" or "密码无法读取" => "Danger",
            _ => "Warning"
        });

        var map = update.Match?.Map;
        var hasMap = map is not null;
        MapText.Text = $"MvM · {map ?? "—"}";
        MapText.ToolTip = map;
        MapPill.Background = BrushResource(hasMap ? "AccentSoft" : "SurfaceSubtle");
        MapPill.BorderBrush = BrushResource(hasMap ? "AccentSoftBorder" : "BorderSubtle");
        MapText.Foreground = BrushResource(hasMap ? "Accent" : "InkSecondary");

        SetDetail(update.Detail, isWarning: update.Detail.Length > 0);
    }

    private void SetDetail(string text, bool isWarning = false, bool isSuccess = false)
    {
        DetailText.Text = text;
        DetailText.Foreground = BrushResource(isWarning ? "Warning" : isSuccess ? "Success" : "Muted");
    }

    private Brush BrushResource(string key) => (Brush)FindResource(key);

    private async Task ReportMonitorFailureAsync(Task task, CancellationTokenSource owner)
    {
        try { await task; }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_monitorStop == owner && !_quitting)
                ShowError("后台监测已停止。", ex);
        }
    }

    private async Task StopMonitorAsync()
    {
        if (_monitorStop is not { } stop || _monitorTask is not { } task)
            return;
        _monitorStop = null;
        _monitorTask = null;
        stop.Cancel();
        try { await task; }
        catch { /* ReportMonitorFailureAsync observes and reports background errors. */ }
        finally { stop.Dispose(); }
    }

    private void OpenWeb(object sender, RoutedEventArgs e) => OpenProfile(sender, steam: false);
    private void OpenSteam(object sender, RoutedEventArgs e) => OpenProfile(sender, steam: true);

    private void OpenProfile(object sender, bool steam)
    {
        if (sender is not FrameworkElement { DataContext: TeammateRecord player })
            return;
        try { using var process = Process.Start(new ProcessStartInfo(steam ? player.SteamUrl : player.ProfileUrl) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError(steam ? "无法通过 Steam 打开主页。" : "无法在浏览器打开主页。", ex);
        }
    }

    private void CopyProfile(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TeammateRecord player })
            return;
        try
        {
            Clipboard.SetText(player.ProfileUrl);
            SetDetail($"已复制「{player.Nickname}」的主页链接。", isSuccess: true);
        }
        catch (ExternalException ex) { ShowError("无法写入剪贴板。", ex); }
    }

    private void OpenMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TeammateRecord player })
            return;
        var detail = new TeammateDetailWindow(player, _storage) { Owner = this };
        detail.PlayerChanged += RefreshPage;
        detail.ShowDialog();
        if (detail.PlayerDeleted)
            SetDetail($"已删除「{player.Nickname}」的记录。", isSuccess: true);
    }

    private void ClearRecords(object sender, RoutedEventArgs e)
    {
        if (_players.Count == 0)
            return;
        var confirm = MessageBox.Show(this,
            $"确定清空全部 {_players.Count} 位历史队友及所有地图任务记录吗？此操作无法撤销。",
            "清空记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            _sessions.ClearAll();
            _match = null;
            SearchBox.Clear();
            RefreshPage();
            SetDetail("已清空全部队友记录。", isSuccess: true);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            ShowError("无法清空本地记录。", ex);
        }
    }

    private void ExportCsv(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "HTML 网页报表（推荐·可直接观看）|*.html|美化 Excel 表格|*.xlsx|CSV 表格（UTF-8 BOM）|*.csv",
            FilterIndex = 1,
            DefaultExt = ".html",
            FileName = _page == RosterPage.Daily
                ? $"TF2-MvM-队友名录-{_selectedDay:yyyy-MM-dd}"
                : "TF2-MvM-队友名录"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            var rows = _view.Cast<TeammateRecord>().ToList();
            DateOnly? day = _page == RosterPage.Daily ? _selectedDay : null;
            var ext = Path.GetExtension(dialog.FileName);
            if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                XlsxExporter.Write(dialog.FileName, rows, day);
                SetDetail($"已导出美化 Excel 表格（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
            else if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                CsvExporter.Write(dialog.FileName, rows, day);
                SetDetail($"已导出 CSV 表格（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
            else
            {
                var encounters = _page == RosterPage.Daily ? _dailyRoster?.Encounters : _storage.ReadAllEncounters();
                HtmlReportExporter.Write(dialog.FileName, rows, encounters, day);
                SetDetail($"已导出 HTML 可视化报表（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowError("无法写入导出文件。", ex);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            if (_tray?.IsRegistered == true)
                Hide();
            else
                Dispatcher.BeginInvoke(new Action(() => _ = QuitAsync()));
        }
        base.OnClosing(e);
    }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private async Task QuitAsync()
    {
        if (_quitting)
            return;
        _quitting = true;
        _tray?.Dispose();
        await StopMonitorAsync();
        Application.Current.Shutdown();
    }

    private void ShowError(string message, Exception error) =>
        MessageBox.Show(this, $"{message}\n{error.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
}
