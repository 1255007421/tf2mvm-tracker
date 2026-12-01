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
    private static readonly DependencyPropertyKey CanCloudVotePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CanCloudVote), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty CanCloudVoteProperty = CanCloudVotePropertyKey.DependencyProperty;
    public bool CanCloudVote => (bool)GetValue(CanCloudVoteProperty);
    private long _cloudIdentityCheck;
    private long? _cloudIdentitySteamId;
    private int _cloudChecks;
    private bool _cloudRatingBusy;
    private string _cloudStatus = "";

    private IReadOnlySet<long> GetOwnSteamIds()
    {
        var ids = new HashSet<long>();
        if (string.IsNullOrWhiteSpace(_detectedSteam.SteamPath))
            _detectedSteam = _steam.Detect();
        if ((_config.SteamIdOverride ?? _steam.DetectSteamId(_detectedSteam.SteamPath)) is { } localOwn &&
            SteamIdentity.IsIndividualSteamId64(localOwn))
            ids.Add(localOwn);
        if (_cloudIdentitySteamId is { } cloudOwn && SteamIdentity.IsIndividualSteamId64(cloudOwn))
            ids.Add(cloudOwn);
        return ids;
    }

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
            case "CloudRate": await RateTeammateInCloudAsync(item); break;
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

    private async void RateTeammateInCloud(object sender, RoutedEventArgs e) => await RateTeammateInCloudAsync(sender);

    private async Task RateTeammateInCloudAsync(object sender)
    {
        if (sender is FrameworkElement { DataContext: TeammateRecord player })
            await EditCloudRatingAsync(this, player);
    }

    private bool EditLocalRating(Window owner, TeammateRecord player)
    {
        if (GetOwnSteamIds().Contains(player.SteamId64))
        {
            ShowCloudRatingWarning(owner, "不能评价本人自己的 Steam 账号。", "本地评价");
            return false;
        }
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
        if (_cloudRatingBusy || _quitting)
            return false;
        if (GetOwnSteamIds().Contains(player.SteamId64))
        {
            ShowCloudRatingWarning(owner, "不能评价本人自己的 Steam 账号。");
            return false;
        }
        _cloudRatingBusy = true;
        var config = _config;
        try
        {
            var token = ReadCloudToken(config);
            var identity = await RequireCloudVotingIdentityAsync(config.CloudServerUrl, token);
            if (_quitting || !owner.IsVisible)
                return false;
            if (identity.SteamId64 == player.SteamId64 || GetOwnSteamIds().Contains(player.SteamId64))
            {
                ShowCloudRatingWarning(owner, "不能评价本人自己的 Steam 账号。");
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
                ShowCloudRatingWarning(owner, ex.Message);
            return false;
        }
        finally { _cloudRatingBusy = false; }
    }

    private async void UploadCloudRatings(object sender, RoutedEventArgs e)
    {
        if (_cloudRatingBusy || _quitting)
            return;
        _cloudRatingBusy = true;
        BatchUploadButton.IsEnabled = false;
        var config = _config;
        try
        {
            var token = ReadCloudToken(config);
            var identity = await RequireCloudVotingIdentityAsync(config.CloudServerUrl, token);
            if (_quitting || !IsVisible)
                return;

            var dialog = new CloudBatchUploadDialogWindow(_storage.ReadLocalRatings(), identity, _cloudTier,
                config.CloudServerUrl, token, _updateLifetime.Token, GetOwnSteamIds()) { Owner = this };
            var completed = dialog.ShowDialog() == true;
            if (_quitting || dialog.Submitted == 0)
                return;

            var (syncMessage, state) = await CheckCloudAsync(config, manual: true, forceSnapshot: true);
            if (!_quitting)
            {
                var message = $"已提交 {dialog.Submitted} 条云端评价。";
                if (!completed)
                    message += $"剩余 {dialog.Pending} 条未确认提交。";
                SetDetail(message + syncMessage, isWarning: !completed || state is null,
                    isSuccess: completed && state is not null);
            }
        }
        catch (OperationCanceledException) when (_quitting) { }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex))
        {
            if (!_quitting)
                ShowCloudRatingWarning(this, ex.Message, "批量上传到云端");
        }
        finally
        {
            _cloudRatingBusy = false;
            if (!_quitting)
                BatchUploadButton.IsEnabled = true;
        }
    }

    private void ShowCloudRatingWarning(Window owner, string message, string title = "云端评价")
    {
        SetDetail(message, isWarning: true);
        if (owner.IsVisible)
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SetCloudVotingAccess(bool canVote)
    {
        if (CanCloudVote == canVote)
            return;
        SetValue(CanCloudVotePropertyKey, canVote);
        RosterActionsColumn.MinWidth = canVote ? 274 : 244;
        RosterActionsColumn.Width = new DataGridLength(canVote ? 278 : 248);
    }

    private async Task RefreshCloudVotingAccessAsync()
    {
        if (_quitting || string.IsNullOrWhiteSpace(_config.ProtectedCloudApiToken) ||
            !CloudTierSyncService.TryNormalizeServerUrl(_config.CloudServerUrl, out _))
            return;
        try
        {
            await CheckCloudIdentityAsync(_config.CloudServerUrl, ReadCloudToken(_config));
        }
        catch (OperationCanceledException) when (_quitting) { }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex)) { }
    }

    private async Task<CloudClientIdentity> RequireCloudVotingIdentityAsync(string serverUrl, string token)
    {
        var identity = await CheckCloudIdentityAsync(serverUrl, token);
        if (!MatchesCloudCredentials(serverUrl, token))
            throw new InvalidOperationException("云端设置已更改，请重试。");
        if (!identity.CanVote)
            throw new InvalidOperationException(CloudTierSyncService.NoVotingRole);
        return identity;
    }

    private async Task<CloudClientIdentity> CheckCloudIdentityAsync(string serverUrl, string token)
    {
        var check = MatchesCloudCredentials(serverUrl, token) ? ++_cloudIdentityCheck : 0;
        var canVote = false;
        long? boundSteamId = null;
        try
        {
            var identity = await _cloudTier.GetClientMeAsync(serverUrl, token, _updateLifetime.Token);
            canVote = identity.CanVote;
            boundSteamId = identity.SteamId64;
            return identity;
        }
        finally
        {
            if (!_quitting && check != 0 && check == _cloudIdentityCheck)
            {
                var steamChanged = _cloudIdentitySteamId != boundSteamId;
                _cloudIdentitySteamId = boundSteamId;
                SetCloudVotingAccess(canVote);
                if (steamChanged && _page == RosterPage.Ratings)
                    RefreshPage();
            }
        }
    }

    private bool MatchesCloudCredentials(string serverUrl, string token)
    {
        if (!CloudTierSyncService.TryNormalizeServerUrl(serverUrl, out var server) ||
            !CloudTierSyncService.TryNormalizeServerUrl(_config.CloudServerUrl, out var savedServer) ||
            !string.Equals(server!.AbsoluteUri, savedServer!.AbsoluteUri, StringComparison.Ordinal))
            return false;
        try { return string.Equals(ReadCloudToken(_config).Trim(), token.Trim(), StringComparison.Ordinal); }
        catch (InvalidOperationException) { return false; }
    }

    private static string ReadCloudToken(AppConfig config)
    {
        try { return ConfigStore.ReadSecret(config.ProtectedCloudApiToken); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new InvalidOperationException("无法读取访问令牌，请在「预警与云端设置」重新填写令牌。", ex);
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
                ShowRiskNotification, config => CheckCloudAsync(config, manual: true), CheckCloudIdentityAsync,
                _updateLifetime.Token) { Owner = owner };
            if (dialog.ShowDialog() != true)
                return null;
            var updated = dialog.SavedConfig;
            _configStore.Save(updated);
            _config = updated;
            _cloudIdentityCheck++;
            SetCloudVotingAccess(dialog.VerifiedCanVote == true);
            if (dialog.VerifiedCanVote is null)
                _ = RefreshCloudVotingAccessAsync();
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
