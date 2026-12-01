using System.Globalization;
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
    private int _cloudChecks;
    private bool _editingCloudRating;
    private string _cloudStatus = "";

    private PlayerTier SelectedTierFilter => TierFilterBox.SelectedValue is PlayerTier value ? value : PlayerTier.None;
    private bool HasRatingFilters => _page == RosterPage.Ratings &&
        (SelectedTierFilter != PlayerTier.None || LocalRatingOnlyBox.IsChecked == true);

    private void TierFilterChanged(object sender, SelectionChangedEventArgs e) => FriendFilterChanged(sender, e);

    private async void RosterMenuClicked(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem item)
            return;
        switch (item.Tag)
        {
            case "Rate": RateTeammate(item, e); break;
            case "CloudRate" when item.DataContext is TeammateRecord player:
                await EditCloudRatingAsync(this, player);
                break;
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
            EditLocalRating(this, player);
    }

    private bool EditLocalRating(Window owner, TeammateRecord player)
    {
        try
        {
            var rating = _storage.ReadRatingMap([player.SteamId64]).GetValueOrDefault(player.SteamId64);
            var editor = new RatingDialogWindow(player with { Rating = rating }) { Owner = owner };
            if (editor.ShowDialog() != true)
                return false;
            if (editor.ClearRequested)
                _storage.DeleteLocalRating(player.SteamId64);
            else
                _storage.UpsertLocalRating(player.SteamId64, player.Nickname, editor.SelectedTier, editor.Reason);
            RefreshPage();
            SetDetail(editor.ClearRequested ? "已清除本地评价。" : "已保存本地评价。", isSuccess: true);
            EvaluateRiskAlerts(_match);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            SetDetail($"无法保存队友评价。{ex.Message}", isWarning: true);
            return false;
        }
    }

    private async Task<bool> EditCloudRatingAsync(Window owner, TeammateRecord player)
    {
        if (_editingCloudRating || _quitting)
            return false;
        _editingCloudRating = true;
        var config = _config;
        try
        {
            var token = ConfigStore.ReadSecret(config.ProtectedCloudApiToken);
            var identity = await _cloudTier.GetClientMeAsync(config.CloudServerUrl, token, _updateLifetime.Token);
            if (_quitting || !owner.IsVisible)
                return false;
            if (!identity.CanVote)
            {
                ShowCloudRatingWarning(owner, CloudTierSyncService.NoVotingRole);
                return false;
            }

            var rating = _storage.ReadRatingMap([player.SteamId64]).GetValueOrDefault(player.SteamId64);
            var editor = new CloudRatingDialogWindow(player with { Rating = rating }, identity, _cloudTier,
                config.CloudServerUrl, token, _updateLifetime.Token) { Owner = owner };
            if (editor.ShowDialog() != true)
                return false;

            var (syncMessage, state) = await CheckCloudAsync(config, manual: true, forceSnapshot: true);
            if (!_quitting)
            {
                var saved = editor.Revoked ? "已撤销云端评价。" : "已提交云端评价。";
                SetDetail(saved + syncMessage, isWarning: state is null, isSuccess: state is not null);
                if (state is null && owner != this)
                    ShowCloudRatingWarning(owner, saved + syncMessage);
            }
            return state is not null;
        }
        catch (OperationCanceledException) when (_quitting) { return false; }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex))
        {
            if (!_quitting)
                ShowCloudRatingWarning(owner, ex is CryptographicException or FormatException
                    ? "无法读取访问令牌，请在「预警与云端设置」重新填写令牌。" : ex.Message);
            return false;
        }
        finally { _editingCloudRating = false; }
    }

    private void ShowCloudRatingWarning(Window owner, string message)
    {
        SetDetail(message, isWarning: true);
        if (owner.IsVisible)
            MessageBox.Show(owner, message, "云端评价", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                ShowRiskNotification, config => CheckCloudAsync(config, manual: true), _cloudTier,
                _updateLifetime.Token) { Owner = owner };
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

    private async Task<(string Message, CloudSyncState? State)> CheckCloudAsync(AppConfig config,
        bool manual, bool forceSnapshot = false)
    {
        _cloudChecks++;
        CheckCloudButton.IsEnabled = false;
        try
        {
            var result = await _cloudTier.SyncIfNeededAsync(config, _updateLifetime.Token, manual, forceSnapshot);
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
            return (result.StatusText, result.State);
        }
        catch (OperationCanceledException) when (_quitting) { return ("", null); }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex))
        {
            var message = $"无法检查云端分级。{ex.Message}";
            if (!_quitting)
                SetDetail(message, isWarning: true);
            return (message, null);
        }
        finally
        {
            _cloudChecks--;
            if (!_quitting)
                CheckCloudButton.IsEnabled = _cloudChecks == 0;
        }
    }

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
