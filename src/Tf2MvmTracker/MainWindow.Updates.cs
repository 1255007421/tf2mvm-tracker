using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;
using Tf2MvmTracker.Views;

namespace Tf2MvmTracker;

public partial class MainWindow
{
    private static readonly string CurrentVersion = ReadAssemblyVersion();
    private readonly UpdateService _updates = new();
    private readonly CancellationTokenSource _updateLifetime = new();
    private UpdateInfo? _pendingUpdate;
    private Task<UpdateInfo?>? _updateCheck;
    private bool _hasCheckedForUpdates;
    private bool _checkingManually;
    private bool _setupOpen;

    private static string ReadAssemblyVersion()
    {
        var assembly = typeof(MainWindow).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    internal static string VersionLabel(string version) => $"v{version.TrimStart('v', 'V')}";

    private void UpdateVersionButton()
    {
        VersionButton.ToolTip = $"当前版本 {VersionLabel(CurrentVersion)} · 点击检查更新";
        if (_pendingUpdate is { } update)
        {
            VersionButton.Content = $"新版本 {VersionLabel(update.Tag)}";
            VersionButton.SetResourceReference(Control.ForegroundProperty, "Warning");
            VersionButton.SetResourceReference(Control.BackgroundProperty, "WarningSoft");
            VersionButton.SetResourceReference(Control.BorderBrushProperty, "WarningBorder");
        }
        else
        {
            VersionButton.Content = VersionLabel(CurrentVersion);
            VersionButton.ClearValue(Control.ForegroundProperty);
            VersionButton.ClearValue(Control.BackgroundProperty);
            VersionButton.ClearValue(Control.BorderBrushProperty);
        }
    }

    private async Task<UpdateInfo?> CheckForUpdatesAsync()
    {
        _hasCheckedForUpdates = true;
        var task = _updateCheck ??= _updates.CheckForUpdatesAsync(CurrentVersion, _updateLifetime.Token);
        try { return await task; }
        finally
        {
            if (ReferenceEquals(_updateCheck, task))
                _updateCheck = null;
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _updateLifetime.Token);
            if (_hasCheckedForUpdates || !_config.AutoCheckUpdates)
                return;
            var info = await CheckForUpdatesAsync();
            if (!_quitting && !_checkingManually && _config.AutoCheckUpdates && info is not null &&
                !string.Equals(info.Tag, _config.SkippedUpdateVersion, StringComparison.OrdinalIgnoreCase))
            {
                _pendingUpdate = info;
                UpdateVersionButton();
                SetDetail("");
            }
        }
        catch (Exception ex) when (IsCheckError(ex) || ex is OperationCanceledException) { }
    }

    private async void OpenUpdates(object sender, RoutedEventArgs e)
    {
        if (_checkingManually || _quitting)
            return;
        _checkingManually = true;
        VersionButton.IsEnabled = false;
        try
        {
            var info = _pendingUpdate;
            if (info is null)
            {
                SetDetail("正在检查新版本…");
                info = await CheckForUpdatesAsync();
            }
            if (_quitting)
                return;
            if (info is null)
            {
                SetDetail($"当前已是最新版本（{VersionLabel(CurrentVersion)}）。", isSuccess: true);
                return;
            }

            _pendingUpdate = info;
            UpdateVersionButton();
            SetDetail("");
            if (_setupOpen || !IsVisible)
                return;
            var dialog = new UpdateDialogWindow(CurrentVersion, info, _updates,
                restartMinimized: WindowState == WindowState.Minimized) { Owner = this };
            dialog.ShowDialog();
            if (dialog.InstallStarted)
                await QuitAsync();
            else if (dialog.SkipRequested)
                SkipUpdate(info);
        }
        catch (OperationCanceledException) when (_quitting) { }
        catch (Exception ex) when (IsCheckError(ex))
        {
            if (!_quitting)
                SetDetail($"检查更新失败。{ex.Message}", isWarning: true);
        }
        finally
        {
            _checkingManually = false;
            if (!_quitting)
                VersionButton.IsEnabled = true;
        }
    }

    private void SkipUpdate(UpdateInfo info)
    {
        var config = _config with { SkippedUpdateVersion = info.Tag };
        try
        {
            _configStore.Save(config);
            _config = config;
            _pendingUpdate = null;
            UpdateVersionButton();
            SetDetail($"已跳过版本 {VersionLabel(info.Tag)}。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetDetail($"无法保存跳过设置。{ex.Message}", isWarning: true);
        }
    }

    private static bool IsCheckError(Exception ex) =>
        ex is HttpRequestException or TimeoutException or JsonException or IOException or InvalidDataException;
}
