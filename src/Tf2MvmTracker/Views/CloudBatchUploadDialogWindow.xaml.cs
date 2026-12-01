using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Views;

public partial class CloudBatchUploadDialogWindow : Window
{
    private readonly IReadOnlyList<LocalRating> _ratings;
    private readonly CloudTierSyncService _cloud;
    private readonly string _serverUrl;
    private readonly string _apiToken;
    private readonly CancellationToken _lifetime;
    private readonly (PlayerTier Tier, CheckBox Box, int Count)[] _tiers;
    private CloudVoteRequest[] _votes = [];
    private int _batchSize = CloudTierSyncService.VoteBatchLimit;
    private bool _busy;

    internal int Submitted { get; private set; }
    internal int Pending => _votes.Length - Submitted;

    internal CloudBatchUploadDialogWindow(IReadOnlyList<LocalRating> ratings, CloudClientIdentity identity,
        CloudTierSyncService cloud, string serverUrl, string apiToken, CancellationToken lifetime,
        IReadOnlySet<long>? excludedSteamIds = null)
    {
        var blocked = excludedSteamIds is null ? new HashSet<long>() : new HashSet<long>(excludedSteamIds);
        if (identity.SteamId64 is { } boundId)
            blocked.Add(boundId);
        _ratings = blocked.Count == 0 ? ratings : ratings.Where(r => !blocked.Contains(r.SteamId64)).ToArray();
        _cloud = cloud;
        _serverUrl = serverUrl;
        _apiToken = apiToken;
        _lifetime = lifetime;
        InitializeComponent();
        WindowTheme.Apply(this);
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height > 0)
            MaxHeight = Math.Max(MinHeight, workArea.Height - 24);
        AccountText.Text = $"评价账号 · {identity.DisplayName}（{identity.Username}）";
        ExpiryBox.ItemsSource = CloudObservationPeriod.Choices;
        ExpiryBox.SelectedIndex = 0;

        var counts = ratings.CountBy(rating => rating.Tier).ToDictionary();
        _tiers =
        [
            (PlayerTier.Red, RedBox, counts.GetValueOrDefault(PlayerTier.Red)),
            (PlayerTier.Orange, OrangeBox, counts.GetValueOrDefault(PlayerTier.Orange)),
            (PlayerTier.Yellow, YellowBox, counts.GetValueOrDefault(PlayerTier.Yellow)),
            (PlayerTier.Green, GreenBox, counts.GetValueOrDefault(PlayerTier.Green))
        ];
        foreach (var (tier, box, count) in _tiers)
        {
            box.Content = $"{PlayerTierHelper.ShortLabel(tier)}（{count}）";
            box.IsEnabled = count > 0;
            box.IsChecked = count > 0;
            box.Checked += (_, _) => UpdatePreview();
            box.Unchecked += (_, _) => UpdatePreview();
        }
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var positive = GreenBox.IsChecked == true ? _tiers.Single(tier => tier.Tier == PlayerTier.Green).Count : 0;
        var total = _tiers.Where(tier => tier.Box.IsChecked == true).Sum(tier => tier.Count);
        VoteCountText.Text = $"预计提交正面 {positive} 条、负面 {total - positive} 条";
        ExpiryBox.IsEnabled = total > positive;
        SubmitButton.IsEnabled = !_busy && total > Submitted;
    }

    private async void SubmitVotes(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        if (Submitted == 0)
        {
            var selected = _tiers.Where(tier => tier.Box.IsChecked == true).Select(tier => tier.Tier).ToHashSet();
            _votes = CloudTierSyncService.MapLocalRatingsToCloudVotes(_ratings, selected, (int)ExpiryBox.SelectedValue);
        }
        if (Pending == 0)
            return;

        _busy = true;
        UploadForm.IsEnabled = SubmitButton.IsEnabled = CancelButton.IsEnabled = false;
        FeedbackText.Visibility = Visibility.Visible;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        try
        {
            while (Pending > 0)
            {
                FeedbackText.Text = $"正在提交云端评价… 已确认 {Submitted} / {_votes.Length} 条。";
                var count = Math.Min(_batchSize, Pending);
                var batch = _votes[Submitted..(Submitted + count)];
                try
                {
                    var result = await _cloud.SubmitCloudVoteBatchAsync(_serverUrl, _apiToken, batch, _lifetime);
                    Submitted += result.Submitted;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge && count > 1)
                {
                    _batchSize = count / 2;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) when (CloudTierSyncService.IsCloudError(ex))
        {
            FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            FeedbackText.Text = Submitted == 0 ? ex.Message
                : $"已确认提交 {Submitted} 条。剩余 {Pending} 条可重试。\n{ex.Message}";
            if (Submitted > 0)
                SubmitButton.Content = "重试剩余评价";
            return;
        }
        finally
        {
            _busy = false;
            UploadForm.IsEnabled = Submitted == 0;
            CancelButton.IsEnabled = true;
            UpdatePreview();
        }

        if (!_lifetime.IsCancellationRequested && IsVisible)
            DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_busy && !_lifetime.IsCancellationRequested)
            e.Cancel = true;
    }
}
