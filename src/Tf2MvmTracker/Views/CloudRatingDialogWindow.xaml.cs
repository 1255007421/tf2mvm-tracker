using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class CloudRatingDialogWindow : Window
{
    private sealed record ObservationPeriod(int Days, string Label);
    private readonly TeammateRecord _player;
    private readonly CloudTierSyncService _cloud;
    private readonly string _serverUrl;
    private readonly string _apiToken;
    private readonly CancellationToken _lifetime;
    private bool _busy;

    internal bool Revoked { get; private set; }

    internal CloudRatingDialogWindow(TeammateRecord player, CloudClientIdentity identity, CloudTierSyncService cloud,
        string serverUrl, string apiToken, CancellationToken lifetime)
    {
        _player = player;
        _cloud = cloud;
        _serverUrl = serverUrl;
        _apiToken = apiToken;
        _lifetime = lifetime;
        InitializeComponent();
        WindowTheme.Apply(this);
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height > 0)
            MaxHeight = Math.Max(MinHeight, workArea.Height - 24);
        NicknameText.Text = player.Nickname;
        NicknameText.ToolTip = player.Nickname;
        SteamIdText.Text = player.SteamId64.ToString(CultureInfo.InvariantCulture);
        AccountText.Text = $"评价账号 · {identity.DisplayName}（{identity.Username}）";
        AccountText.ToolTip = AccountText.Text;
        if (player.Rating?.Cloud is { } reference)
            CloudReferenceText.Text = PlayerTierHelper.CloudDetails(reference);
        else
            CloudCard.Visibility = Visibility.Collapsed;
        ExpiryBox.ItemsSource = new ObservationPeriod[] { new(0, "永久"), new(30, "30 天"), new(90, "90 天"), new(180, "180 天") };
        ExpiryBox.SelectedIndex = 0;
        PositiveRadio.Checked += (_, _) => ExpiryPanel.Visibility = Visibility.Collapsed;
        NegativeRadio.Checked += (_, _) => ExpiryPanel.Visibility = Visibility.Visible;
    }

    private async void SubmitVote(object sender, RoutedEventArgs e)
    {
        var negative = NegativeRadio.IsChecked == true;
        var direction = negative ? CloudVoteDirection.Negative : CloudVoteDirection.Positive;
        var days = negative ? (int?)ExpiryBox.SelectedValue : null;
        var vote = new CloudVoteRequest(_player.SteamId64, _player.Nickname, direction, ReasonBox.Text.Trim(), days);
        await CompleteVoteAsync(() => _cloud.SubmitCloudVoteAsync(_serverUrl, _apiToken, vote, _lifetime), revoke: false);
    }

    private async void RevokeVote(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "撤销后服务器会重新计算该队友的云端分级。",
            "撤销我的云端评价", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await CompleteVoteAsync(() => _cloud.RevokeCloudVoteAsync(_serverUrl, _apiToken, _player.SteamId64, _lifetime),
            revoke: true);
    }

    private async Task CompleteVoteAsync(Func<Task<CloudVoteResult>> send, bool revoke)
    {
        if (_busy)
            return;
        SetBusy(true);
        FeedbackText.Visibility = Visibility.Visible;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        FeedbackText.Text = revoke ? "正在撤销云端评价…" : "正在提交云端评价…";
        try
        {
            await send();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex))
        {
            FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            FeedbackText.Text = ex.Message;
            return;
        }
        finally { SetBusy(false); }
        if (_lifetime.IsCancellationRequested || !IsVisible)
            return;
        Revoked = revoke;
        DialogResult = true;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        EditorForm.IsEnabled = SubmitButton.IsEnabled = RevokeButton.IsEnabled = CancelButton.IsEnabled = !busy;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_busy && !_lifetime.IsCancellationRequested)
            e.Cancel = true;
    }
}
