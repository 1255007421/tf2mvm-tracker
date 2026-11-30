using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class UpdateDialogWindow : Window
{
    private readonly UpdateInfo _info;
    private readonly UpdateService _updates;
    private readonly bool _restartMinimized;
    private readonly bool _canInstall;
    private CancellationTokenSource? _download;
    private bool _closeAfterDownload;

    internal bool InstallStarted { get; private set; }
    internal bool SkipRequested { get; private set; }

    internal UpdateDialogWindow(string currentVersion, UpdateInfo info, UpdateService updates, bool restartMinimized)
    {
        InitializeComponent();
        WindowTheme.Apply(this);
        _info = info;
        _updates = updates;
        _restartMinimized = restartMinimized;

        VersionsText.Text = $"{MainWindow.VersionLabel(currentVersion)} → {MainWindow.VersionLabel(info.Tag)}";
        VersionsText.ToolTip = info.Name;
        ReleaseDateText.Text = info.PublishedAt?.ToLocalTime().ToString("'发布于' yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            ?? "发布日期未知";
        NotesBox.Text = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "此版本暂无更新说明。" : info.ReleaseNotes;

        var canReplace = UpdateService.CanSelfReplace(Environment.ProcessPath);
        _canInstall = info.Asset is not null && canReplace;
        DownloadButton.Visibility = _canInstall ? Visibility.Visible : Visibility.Collapsed;
        var description = _canInstall ? info.Asset!.Name : canReplace ? "此版本未提供适用的安装文件。"
            : "当前运行于开发模式。可前往 Release 页面获取发布版。";
        SetStatus(description);
    }

    private void SetStatus(string text, bool warning = false)
    {
        DownloadStatus.Text = text;
        DownloadStatus.SetResourceReference(TextBlock.ForegroundProperty, warning ? "Warning" : "Muted");
    }

    private async void Download(object sender, RoutedEventArgs e)
    {
        if (!_canInstall || _download is not null)
            return;

        using var download = new CancellationTokenSource();
        _download = download;
        ConfigureDownloadControls(busy: true);
        SetStatus("正在下载更新…");
        DownloadProgress.Value = 0;
        var progress = new Progress<double>(value =>
        {
            if (_download != download || download.IsCancellationRequested)
                return;
            DownloadProgress.Value = value * 100;
            SetStatus(value < 1 ? $"正在下载更新（{value:P0}）…" : "正在校验更新文件…");
        });

        try
        {
            var staged = await _updates.DownloadAndStageUpdateAsync(_info, progress, download.Token);
            download.Token.ThrowIfCancellationRequested();
            _updates.StartUpdater(staged, _restartMinimized);
            InstallStarted = true;
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            SetStatus("已取消下载。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            SetStatus($"无法安装更新。{ex.Message}", warning: true);
        }
        finally
        {
            _download = null;
            ConfigureDownloadControls(busy: false);
        }

        if (InstallStarted)
            DialogResult = true;
        else if (_closeAfterDownload)
            Close();
    }

    private void ConfigureDownloadControls(bool busy)
    {
        DownloadProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        DownloadButton.IsEnabled = ReleaseButton.IsEnabled = SkipButton.IsEnabled = !busy;
        LaterButton.Content = busy ? "取消下载" : "稍后再说";
        LaterButton.IsCancel = !busy;
    }

    private void OpenRelease(object sender, RoutedEventArgs e)
    {
        try { using var process = Process.Start(new ProcessStartInfo(_info.ReleaseUrl) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetStatus($"无法打开 Release 页面。{ex.Message}", warning: true);
        }
    }

    private void Skip(object sender, RoutedEventArgs e)
    {
        SkipRequested = true;
        DialogResult = true;
    }

    private void Later(object sender, RoutedEventArgs e)
    {
        if (_download is { } download)
            download.Cancel();
        else
            Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_download is { } download)
        {
            _closeAfterDownload = true;
            e.Cancel = true;
            download.Cancel();
        }
        base.OnClosing(e);
    }
}
