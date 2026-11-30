using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;
using Tf2MvmTracker.Views;

namespace Tf2MvmTracker;

public partial class MainWindow
{
    private sealed record TierFilterChoice(PlayerTier Tier, string Label);
    private static readonly TierFilterChoice[] TierFilters =
    [
        new(PlayerTier.None, "全部分级"), new(PlayerTier.Red, "红"), new(PlayerTier.Orange, "橙"),
        new(PlayerTier.Yellow, "黄"), new(PlayerTier.Green, "绿"), new(PlayerTier.Reliable, "★ 可靠")
    ];
    private readonly MatchAlertService _riskAlerts = new();
    private readonly AlertSoundPlayer _alertSoundPlayer;
    private readonly CloudTierSyncService _cloudTier;
    private bool _checkingCloud;
    private bool _uploadingRatings;
    private string _cloudStatus = "";

    private PlayerTier SelectedTierFilter => TierFilterBox.SelectedValue is PlayerTier value ? value : PlayerTier.None;
    private bool HasRatingFilters => _page == RosterPage.Ratings &&
        (SelectedTierFilter != PlayerTier.None || LocalRatingOnlyBox.IsChecked == true);

    private void TierFilterChanged(object sender, SelectionChangedEventArgs e) => FriendFilterChanged(sender, e);

    private void RosterMenuClicked(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem item)
            return;
        switch (item.Tag)
        {
            case "Rate": RateTeammate(item, e); break;
            case "Web": OpenWeb(item, e); break;
            case "Steam": OpenSteam(item, e); break;
            case "CopyProfile": CopyProfile(item, e); break;
            case "CopySteamId": CopySteamId(item, e); break;
            case "More": OpenMore(item, e); break;
        }
    }

    private void RateTeammate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TeammateRecord player })
            EditRating(this, player);
    }

    private bool EditRating(Window owner, TeammateRecord player)
    {
        try
        {
            var rating = _storage.ReadRatingMap([player.SteamId64]).GetValueOrDefault(player.SteamId64);
            var editor = new RatingDialogWindow(player with { Rating = rating },
                CloudTierSyncService.TryNormalizeServerUrl(_config.CloudServerUrl, out _)) { Owner = owner };
            if (editor.ShowDialog() != true)
                return false;
            if (editor.ClearRequested)
                _storage.DeleteLocalRating(player.SteamId64);
            else
                _storage.UpsertLocalRating(player.SteamId64, player.Nickname, editor.SelectedTier, editor.Reason);
            RefreshPage();
            SetDetail(editor.ClearRequested ? "已清除本地评价。" : "已保存本地评价。", isSuccess: true);
            EvaluateRiskAlerts(_match);
            if (!editor.ClearRequested && editor.UploadRequested)
                _ = UploadRatingsAsync(player.SteamId64, confirm: false);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            SetDetail($"无法保存队友评价。{ex.Message}", isWarning: true);
            return false;
        }
    }

    private void CopySteamId(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TeammateRecord player })
            return;
        try
        {
            Clipboard.SetText(player.SteamId64.ToString(CultureInfo.InvariantCulture));
            SetDetail($"已复制「{player.Nickname}」的 SteamID64。", isSuccess: true);
        }
        catch (ExternalException ex) { ShowError("无法写入剪贴板。", ex); }
    }

    private void ExportRatings(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "本地评价完整包（JSON）|*.json|本地评价表格（UTF-8 BOM CSV）|*.csv",
            DefaultExt = ".json", FileName = $"TF2-MvM-本地评价-{DateTime.Today:yyyy-MM-dd}"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            var local = _storage.ReadLocalRatings();
            if (Path.GetExtension(dialog.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                RatingTransferService.ExportCsv(dialog.FileName, local);
            else
                RatingTransferService.ExportJson(dialog.FileName, local);
            SetDetail($"已导出 {local.Count} 条本地评价。", isSuccess: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            SetDetail($"无法导出评价。{ex.Message}", isWarning: true);
        }
    }

    private void ImportRatings(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "导入本地评价", Filter = "本地评价完整包（JSON）|*.json" };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            var result = RatingTransferService.ImportJson(dialog.FileName, _storage);
            RefreshPage();
            SetDetail($"评价导入完成 · 新增 {result.Added} · 更新 {result.Updated} · 跳过 {result.Skipped}", isSuccess: true);
            EvaluateRiskAlerts(_match);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or SqliteException)
        {
            SetDetail($"无法导入评价。{ex.Message}", isWarning: true);
        }
    }

    private void OpenAlertSettings(object sender, RoutedEventArgs e) => ShowAlertSettings(this);

    private AppConfig? ShowAlertSettings(Window owner)
    {
        try
        {
            var state = _storage.ReadCloudSyncState();
            var dialog = new AlertAndCloudSettingsWindow(_config, state, _alertSoundPlayer,
                ShowRiskNotification, CheckCloudAsync) { Owner = owner };
            if (dialog.ShowDialog() != true)
                return null;
            var updated = dialog.SavedConfig;
            _configStore.Save(updated);
            _config = updated;
            if (!updated.EnableCloudTierSync)
                _cloudStatus = "";
            SetDetail("已保存预警与云端设置。", isSuccess: true);
            EvaluateRiskAlerts(_match);
            return updated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            SetDetail($"无法应用预警与云端设置。{ex.Message}", isWarning: true);
            return null;
        }
    }

    private async void CheckCloudTiers(object sender, RoutedEventArgs e)
    {
        if (!CloudTierSyncService.TryNormalizeServerUrl(_config.CloudServerUrl, out _))
        {
            SetDetail("请先在预警与云端设置中填写云端服务地址。", isWarning: true);
            ShowAlertSettings(this);
            return;
        }
        await CheckCloudAsync(_config, manual: true);
    }

    private async Task<string> CheckCloudAsync(AppConfig config, bool manual)
    {
        if (_checkingCloud)
            return "正在检查云端分级，请稍候。";
        _checkingCloud = true;
        CheckCloudButton.IsEnabled = false;
        try
        {
            var result = await _cloudTier.SyncIfNeededAsync(config, _updateLifetime.Token, manual);
            if (!_quitting && result.Status != CloudSyncStatus.Disabled)
            {
                _cloudStatus = result.StatusText;
                if (result.Status == CloudSyncStatus.Updated)
                {
                    RefreshPage();
                    EvaluateRiskAlerts(_match);
                }
                SetDetail(_cloudStatus, isSuccess: true);
            }
            return result.StatusText;
        }
        catch (OperationCanceledException) when (_quitting) { return ""; }
        catch (Exception ex) when (IsCloudError(ex))
        {
            var message = $"无法检查云端分级。{ex.Message}";
            if (!_quitting)
                SetDetail(message, isWarning: true);
            return message;
        }
        finally
        {
            _checkingCloud = false;
            if (!_quitting)
                CheckCloudButton.IsEnabled = true;
        }
    }

    private async void UploadRatings(object sender, RoutedEventArgs e) => await UploadRatingsAsync(null, confirm: true);

    private async Task UploadRatingsAsync(long? onlyPlayer, bool confirm)
    {
        if (_uploadingRatings || _quitting)
            return;
        var config = _config;
        if (!CloudTierSyncService.TryNormalizeServerUrl(config.CloudServerUrl, out var server))
        {
            SetDetail("请先在预警与云端设置中填写云端服务地址。", isWarning: true);
            ShowAlertSettings(this);
            return;
        }
        var reporter = config.SteamIdOverride ?? _steam.DetectSteamId(_detectedSteam.SteamPath);
        if (reporter is null || !SteamIdentity.IsIndividualSteamId64(reporter.Value))
        {
            SetDetail("请先在配置向导填写有效的本人 SteamID64，再上传对局记录。", isWarning: true);
            return;
        }
        try
        {
            var entries = _cloudTier.PrepareSightings(_match, reporter.Value, onlyPlayer);
            if (entries.Count == 0)
            {
                SetDetail("没有对应的真实 MvM 对局记录可供上传。", isWarning: true);
                return;
            }
            if (confirm && MessageBox.Show(this,
                $"将向 {server!.Authority} 上传 {entries.Count} 条已记录的 MvM 对局观察。内容包括本人 SteamID64、队友昵称及 SteamID64、对局信息和已有的本地评价。",
                "上传到云端", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
            _uploadingRatings = true;
            UploadRatingsButton.IsEnabled = false;
            var token = ConfigStore.ReadSecret(config.ProtectedCloudApiToken);
            var result = await _cloudTier.UploadSightingsAsync(
                config.CloudServerUrl, token, reporter.Value, entries, _updateLifetime.Token);
            if (!_quitting)
                SetDetail($"云端上报完成 · 接收 {result.Accepted} · 跳过 {result.Skipped}", isSuccess: true);
        }
        catch (OperationCanceledException) when (_quitting) { }
        catch (Exception ex) when (IsCloudError(ex))
        {
            if (!_quitting)
                SetDetail($"无法上传对局记录。{ex.Message}", isWarning: true);
        }
        finally
        {
            _uploadingRatings = false;
            if (!_quitting)
                UploadRatingsButton.IsEnabled = true;
        }
    }

    private static bool IsCloudError(Exception ex) => ex is HttpRequestException or TimeoutException or IOException or
        InvalidDataException or JsonException or SqliteException or InvalidOperationException or CryptographicException or FormatException;

    private void EvaluateRiskAlerts(CurrentMatch? match)
    {
        try
        {
            var ratings = match is not null && _config.EnableRiskAlerts ?
                _storage.ReadRatingMap(match.Players.Select(player => player.SteamId64)) : [];
            var alerts = _riskAlerts.Evaluate(match, ratings, _config);
            foreach (var notification in alerts.Notifications)
                ShowRiskNotification(notification);
            if (_config.EnableAlertSound && alerts.SoundTier != PlayerTier.None)
            {
                var sound = alerts.SoundTier == PlayerTier.Red ? _config.RedAlertSound : _config.OrangeAlertSound;
                _ = _alertSoundPlayer.PlayAsync(sound, alerts.SoundTier, _config.TfPath, _config.AlertSoundVolume);
            }
        }
        catch (SqliteException)
        {
            SetDetail("暂时无法读取风险评价。", isWarning: true);
        }
    }

    private void ShowRiskNotification(RiskNotification notification)
    {
        if (_tray?.ShowNotification(notification.Title, notification.Message, notification.Tier == PlayerTier.Red) != true)
            SetDetail(notification.Title + " · " + notification.Message, isWarning: true);
    }
}
