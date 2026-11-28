using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;
using Tf2MvmTracker.Views;

namespace Tf2MvmTracker;

public partial class MainWindow : Window
{
    private readonly List<TeammateRecord> _players = new();
    private readonly ICollectionView _view;
    private readonly ConfigStore _configStore;
    private readonly StorageService _storage;
    private readonly SessionTracker _sessions;
    private readonly TrackerMonitor _monitor;
    private readonly SteamPathDetector _steam = new();
    private readonly TrayIconHost _tray;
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
        _monitor = new TrackerMonitor(storage, _sessions, _steam);

        _view = CollectionViewSource.GetDefaultView(_players);
        _view.Filter = MatchesSearch;
        _view.SortDescriptions.Add(new SortDescription(nameof(TeammateRecord.LastSeenLocal), ListSortDirection.Descending));
        PlayersGrid.ItemsSource = _view;
        UpdatePlayers(storage.ReadPlayers());

        _tray = new TrayIconHost(Title, RestoreWindow, () => _ = QuitAsync());
        ContentRendered += InitializeSettings;
    }

    private void FitToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && Width > workArea.Width - 24)
            Width = Math.Max(MinWidth, workArea.Width - 24);
        if (workArea.Height > 0 && Height > workArea.Height - 24)
            Height = Math.Max(MinHeight, workArea.Height - 24);
    }

    private async void InitializeSettings(object? sender, EventArgs e)
    {
        ContentRendered -= InitializeSettings;
        try { _config = _configStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowError("无法读取原有设置。可在配置向导重新保存。", ex);
        }

        if (!_config.SetupCompleted)
            ShowSetup();
        if (!_quitting)
            await RestartMonitorAsync();
    }

    private async void OpenSetup(object sender, RoutedEventArgs e)
    {
        if (ShowSetup() && !_quitting)
            await RestartMonitorAsync();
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
            if (update.Players is not null)
                UpdatePlayers(update.Players);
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

        var hasMap = update.Map.Length > 0;
        MapText.Text = $"MvM · {(hasMap ? update.Map : "—")}";
        MapText.ToolTip = hasMap ? update.Map : null;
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

    private void UpdatePlayers(IReadOnlyList<TeammateRecord> players)
    {
        var selectedId = (PlayersGrid.SelectedItem as TeammateRecord)?.SteamId64;
        _players.Clear();
        _players.AddRange(players);
        _view.Refresh();
        if (selectedId is { } id)
            PlayersGrid.SelectedItem = _view.Cast<TeammateRecord>().FirstOrDefault(player => player.SteamId64 == id);
        UpdateCount();
    }

    private bool MatchesSearch(object row)
    {
        if (row is not TeammateRecord player)
            return false;
        var query = SearchBox.Text.Trim();
        return query.Length == 0 || player.Nickname.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               player.SteamId64.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal) ||
               player.LastMap.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = SearchBox.Text.Length > 0;
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        if (ClearSearchButton is not null)
            ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (_view is null)
            return;
        _view.Refresh();
        UpdateCount();
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void WindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void UpdateCount()
    {
        var visible = _view.Cast<TeammateRecord>().Count();
        var total = _players.Count;
        var filtering = SearchBox.Text.Trim().Length > 0;
        CountText.Text = filtering && visible != total ? $"显示 {visible} / {total} 位队友" : $"{visible} 位队友";
        ClearButton.IsEnabled = total > 0;

        EmptyStatePanel.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (filtering)
        {
            EmptyText.Text = "没有匹配的队友";
            EmptySubText.Text = "试试更换关键词，或清空搜索条件查看全部历史记录。";
            EmptyActionButton.Content = "清空搜索";
        }
        else
        {
            EmptyText.Text = "加入 MvM 服务器后，队友会显示在这里";
            EmptySubText.Text = "进入 mvm_ 地图的官方或社区服后自动捕获；若仅使用热键模式，请在游戏内按配置的热键记录。";
            EmptyActionButton.Content = "打开配置向导";
        }
    }

    private void EmptyActionClick(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Trim().Length > 0)
            ClearSearch(sender, e);
        else
            OpenSetup(sender, e);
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
        if (detail.ShowDialog() == true && detail.PlayerDeleted)
        {
            UpdatePlayers(_storage.ReadPlayers());
            SetDetail($"已删除「{player.Nickname}」的记录。", isSuccess: true);
        }
    }

    private void ClearRecords(object sender, RoutedEventArgs e)
    {
        if (_players.Count == 0)
            return;
        var confirm = MessageBox.Show(this,
            $"确定清空全部 {_players.Count} 位队友及所有地图任务记录吗？此操作无法撤销。",
            "清空记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            _storage.ClearAll();
            _sessions.Reset();
            SearchBox.Clear();
            UpdatePlayers([]);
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
            FileName = "TF2-MvM-队友名录"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            var rows = _view.Cast<TeammateRecord>().ToList();
            var ext = Path.GetExtension(dialog.FileName);
            if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                XlsxExporter.Write(dialog.FileName, rows);
                SetDetail($"已导出美化 Excel 表格（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
            else if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                CsvExporter.Write(dialog.FileName, rows);
                SetDetail($"已导出 CSV 表格（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
            else
            {
                HtmlReportExporter.Write(dialog.FileName, rows, _storage.ReadAllEncounters());
                SetDetail($"已导出 HTML 可视化报表（{Path.GetFileName(dialog.FileName)}）。", isSuccess: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("无法写入导出文件。", ex);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            if (_tray.IsRegistered)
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
        _tray.Dispose();
        await StopMonitorAsync();
        Application.Current.Shutdown();
    }

    private void ShowError(string message, Exception error) =>
        MessageBox.Show(this, $"{message}\n{error.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
}
