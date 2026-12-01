using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;
using Tf2MvmTracker.Views;

namespace Tf2MvmTracker
{
    public partial class MainWindow
    {
        private readonly List<TeammateRecord> _players = [];
        private readonly Dictionary<RosterPage, (string Search, bool FriendsOnly, SortDescription[] Sort)> _pageState = [];
        private ICollectionView _view = null!;
        private RosterPage _page = RosterPage.Current;
        private CurrentMatch? _match;
        private DailyRoster? _dailyRoster;
        private DateOnly _selectedDay = DateOnly.FromDateTime(DateTime.Today);
        private IReadOnlyList<DateOnly> _recordedDates = [];
        private bool _changingPageOrDate;
        private long _historyRevision;

        private void InitializeRoster()
        {
            var menu = (ContextMenu)FindResource("RosterContextMenu");
            menu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler(RosterMenuClicked));
            TierFilterBox.ItemsSource = TierFilters;
            TierFilterBox.SelectedIndex = 0;
            _view = CollectionViewSource.GetDefaultView(_players);
            _view.Filter = MatchesSearch;
            _view.SortDescriptions.Add(new SortDescription(nameof(TeammateRecord.LastSeenLocal), ListSortDirection.Descending));
            PlayersGrid.ItemsSource = _view;
            DayPicker.SelectedDate = DateTime.Today;
            ApplyPage();
        }

        private IReadOnlySet<long> ReadSteamFriends()
        {
            if (string.IsNullOrWhiteSpace(_detectedSteam.SteamPath))
                _detectedSteam = _steam.Detect();
            var ownId = _config.SteamIdOverride ?? _steam.DetectSteamId(_detectedSteam.SteamPath);
            return _steamFriends.ReadFriends(_detectedSteam.SteamPath, ownId);
        }

        private void PageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_view is null || !ReferenceEquals(e.Source, PageTabs) || PageTabs.SelectedItem is not ListBoxItem { Tag: RosterPage page })
                return;

            _pageState[_page] = (SearchBox.Text, FriendsOnlyBox.IsChecked == true, _view.SortDescriptions.ToArray());
            _page = page;
            _changingPageOrDate = true;
            try
            {
                var saved = _pageState.GetValueOrDefault(page,
                    ("", false, [new SortDescription(page == RosterPage.Ratings ? nameof(TeammateRecord.RatingUpdatedLocal) :
                        nameof(TeammateRecord.LastSeenLocal), ListSortDirection.Descending)]));
                SearchBox.Text = saved.Search;
                FriendsOnlyBox.IsChecked = saved.FriendsOnly;
                using (_view.DeferRefresh())
                {
                    _view.SortDescriptions.Clear();
                    foreach (var sort in saved.Sort)
                        _view.SortDescriptions.Add(sort);
                }
                foreach (var column in PlayersGrid.Columns)
                    column.SortDirection = saved.Sort.Length > 0 && column.SortMemberPath == saved.Sort[0].PropertyName
                        ? saved.Sort[0].Direction : null;
            }
            finally { _changingPageOrDate = false; }
            ApplyPage();
        }

        private void ApplyPage()
        {
            var ratingsPage = _page == RosterPage.Ratings;
            DatePanel.Visibility = _page == RosterPage.Daily ? Visibility.Visible : Visibility.Collapsed;
            RatingsPanel.Visibility = ratingsPage ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.Visibility = _page == RosterPage.History ? Visibility.Visible : Visibility.Collapsed;
            ExportButton.Visibility = _page is RosterPage.History or RosterPage.Daily ? Visibility.Visible : Visibility.Collapsed;
            ExportButton.Content = _page == RosterPage.Daily ? "导出当天名录" : "导出名录";
            MapColumn.Visibility = ExportButton.Visibility;
            MapColumn.Header = _page == RosterPage.Daily ? "当天地图 / 任务" : "最近地图";
            MapColumn.Width = new DataGridLength(_page == RosterPage.Daily ? 2 : 1, DataGridLengthUnitType.Star);
            FirstSeenColumn.Visibility = LastSeenColumn.Visibility =
                _page is RosterPage.Daily or RosterPage.Ratings ? Visibility.Collapsed : Visibility.Visible;
            DailyTimeColumn.Visibility = _page == RosterPage.Daily ? Visibility.Visible : Visibility.Collapsed;
            MapCountColumn.Visibility = ratingsPage ? Visibility.Collapsed : Visibility.Visible;
            RatingSourceColumn.Visibility = RatingReasonColumn.Visibility = RatingTimeColumn.Visibility = RatingsPanel.Visibility;
            FirstSeenColumn.Header = _page == RosterPage.Current ? "本局首次" : "首次遇到";
            LastSeenColumn.Header = _page == RosterPage.Current ? "本局最近" : "最近遇到";
            MapCountColumn.Header = _page switch
            {
                RosterPage.Current => "历史地图数",
                RosterPage.Daily => "当天地图数",
                _ => "地图数"
            };
            SearchPlaceholder.Text = _page switch
            {
                RosterPage.Current or RosterPage.Ratings => "搜索昵称、SteamID64 或评价… (Ctrl+F)",
                _ => "搜索昵称、SteamID64、地图或评价… (Ctrl+F)"
            };
            RefreshPage();
        }

        private void ApplyRosterUpdate(MonitorUpdate update)
        {
            var matchChanged = _match != update.Match;
            var historyChanged = _historyRevision != update.HistoryRevision;
            _match = update.Match;
            _historyRevision = update.HistoryRevision;
            if ((_page == RosterPage.Current && matchChanged) || historyChanged)
                RefreshPage();
        }

        private void RefreshPage()
        {
            UpdateMatchPanel();
            var steamFriends = ReadSteamFriends();
            IReadOnlyList<TeammateRecord> rows;
            try
            {
                rows = _page switch
                {
                    RosterPage.Current => _match is { } match ? _storage.ReadCurrentPlayers(match, steamFriends) : [],
                    RosterPage.History => _storage.ReadPlayers(steamFriends),
                    RosterPage.Daily => ReadDailyPage(steamFriends),
                    RosterPage.Ratings => _storage.ReadRatedTeammates(steamFriends, GetOwnSteamIds()),
                    _ => throw new ArgumentOutOfRangeException()
                };
            }
            catch (SqliteException)
            {
                SetDetail("暂时无法读取本地数据库。", isWarning: true);
                if (_page != RosterPage.Current)
                    return;
                rows = _match is { } match ? match.Players.Select(player => new TeammateRecord(
                    player.SteamId64, player.Nickname, player.FirstSeen, player.LastSeen, 0, match.Map,
                    steamFriends.Contains(player.SteamId64))).ToList() : [];
            }
            var selectedId = (PlayersGrid.SelectedItem as TeammateRecord)?.SteamId64;
            _players.Clear();
            _players.AddRange(rows);
            _view.Refresh();
            if (selectedId is { } id)
                PlayersGrid.SelectedItem = _view.Cast<TeammateRecord>().FirstOrDefault(p => p.SteamId64 == id);
            UpdateCount();
        }

        private void UpdateMatchPanel()
        {
            var visible = _page == RosterPage.Current && _match is not null;
            MatchPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible || _match is not { } match)
                return;

            var minutes = Math.Max(0, (int)(DateTimeOffset.UtcNow - match.StartedAt).TotalMinutes);
            MatchMapText.Text = match.Map;
            var mission = MissionNameFormatter.Parse(match.Map, match.Mission);
            MatchDifficultyBadge.Tag = mission.Difficulty;
            MatchDifficultyBadge.Content = mission.DifficultyLabel;
            MatchMissionText.Text = mission.CleanTitle;
            MatchMissionText.ToolTip = mission.DisplayName;
            MatchProgressText.Text = match.IsW666 ? $"w666 · 已玩 {minutes} 分钟" :
                match.WaitingForWave ? "等待波次" :
                match.Wave is { } wave ? $"当前波次 {wave}/{match.WaveTotal}" : $"已玩 {minutes} 分钟";
            MatchQualificationText.Text = match.IsQualified ? "已达标 · 已计入地图数" : match.IsW666
                ? $"满 {SessionTracker.W666Threshold.TotalMinutes:0} 分钟计入地图数"
                : match.WaveTotal is not null || match.WaitingForWave ? "过半后计入地图数"
                : $"满 {SessionTracker.UnknownWaveThreshold.TotalMinutes:0} 分钟计入地图数";
            MatchQualificationText.SetResourceReference(TextBlock.ForegroundProperty, match.IsQualified ? "Success" : "Accent");
        }

        private IReadOnlyList<TeammateRecord> ReadDailyPage(IReadOnlySet<long> steamFriends)
        {
            _dailyRoster = _storage.ReadPlayersByDate(_selectedDay, steamFriends);
            var dates = _storage.ReadRecordedDates();
            _changingPageOrDate = true;
            try
            {
                if (!_recordedDates.SequenceEqual(dates))
                {
                    _recordedDates = dates;
                    RecentDatesBox.ItemsSource = dates;
                }
                RecentDatesBox.SelectedItem = dates.Contains(_selectedDay) ? _selectedDay : null;
                RecentDatesLabel.Visibility = RecentDatesBox.Visibility = dates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                PreviousDayButton.IsEnabled = _selectedDay > DateOnly.MinValue;
                NextDayButton.IsEnabled = _selectedDay < DateOnly.MaxValue;
            }
            finally { _changingPageOrDate = false; }
            return _dailyRoster.Players;
        }

        private void DayChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DayPicker.SelectedDate is not { } selected)
            {
                DayPicker.SelectedDate = _selectedDay.ToDateTime(TimeOnly.MinValue);
                return;
            }
            _selectedDay = DateOnly.FromDateTime(selected);
            if (_view is not null && _page == RosterPage.Daily)
                RefreshPage();
        }

        private void DateValidationError(object sender, DatePickerDateValidationErrorEventArgs e)
        {
            e.ThrowException = false;
            SetDetail("请输入有效日期，例如 2026/11/30。", isWarning: true);
        }

        private void RecentDateChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_changingPageOrDate && RecentDatesBox.SelectedItem is DateOnly day)
                DayPicker.SelectedDate = day.ToDateTime(TimeOnly.MinValue);
        }

        private void PreviousDay(object sender, RoutedEventArgs e) => DayPicker.SelectedDate = _selectedDay.AddDays(-1).ToDateTime(TimeOnly.MinValue);
        private void NextDay(object sender, RoutedEventArgs e) => DayPicker.SelectedDate = _selectedDay.AddDays(1).ToDateTime(TimeOnly.MinValue);
        private void GoToday(object sender, RoutedEventArgs e) => DayPicker.SelectedDate = DateTime.Today;
        private void GoYesterday(object sender, RoutedEventArgs e) => DayPicker.SelectedDate = DateTime.Today.AddDays(-1);

        private bool MatchesSearch(object row)
        {
            if (row is not TeammateRecord player)
                return false;
            if (FriendsOnlyBox?.IsChecked == true && !player.IsFriend)
                return false;
            if (_page == RosterPage.Ratings &&
                ((LocalRatingOnlyBox.IsChecked == true && player.Rating?.Local is null) ||
                 (SelectedTierFilter != PlayerTier.None && player.DisplayTier != SelectedTierFilter)))
                return false;
            var query = SearchBox.Text.Trim();
            return query.Length == 0 || player.Nickname.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                player.SteamId64.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal) ||
                player.MapSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (player.HasRecentDifficulty && player.RecentDifficultyLabel.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (player.Rating is { } rating && (rating.EffectiveReason.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    rating.Cloud?.Reason.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                    PlayerTierHelper.FullLabel(rating.DisplayTier).Contains(query, StringComparison.OrdinalIgnoreCase))) ||
                (player.IsFriend && "好友".Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        private void SearchChanged(object sender, TextChangedEventArgs e)
        {
            var hasText = SearchBox.Text.Length > 0;
            if (SearchPlaceholder is not null)
                SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            if (ClearSearchButton is not null)
                ClearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            if (_view is null || _changingPageOrDate)
                return;
            _view.Refresh();
            UpdateCount();
        }

        private void FriendFilterChanged(object sender, RoutedEventArgs e)
        {
            if (_view is null || _changingPageOrDate)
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
            var visibleList = _view.Cast<TeammateRecord>().ToList();
            var visible = visibleList.Count;
            var visibleFriends = visibleList.Count(player => player.IsFriend);
            var total = _players.Count;
            var hasQuery = SearchBox.Text.Trim().Length > 0;
            var friendsOnly = FriendsOnlyBox.IsChecked == true;
            var ratingFilter = HasRatingFilters;
            var filtering = hasQuery || friendsOnly || ratingFilter;

            var baseCount = filtering && visible != total ? $"显示 {visible} / {total} 位队友" : $"{visible} 位队友";
            CountText.Text = visibleFriends > 0 && !friendsOnly
                ? $"{baseCount} · 含 {visibleFriends} 位好友"
                : baseCount;

            ClearButton.IsEnabled = total > 0;
            ExportButton.IsEnabled = visible > 0;
            EmptyStatePanel.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            var noCurrentMatch = _page == RosterPage.Current && _match is null;
            EmptyHistoryButton.Visibility = noCurrentMatch && !filtering ? Visibility.Visible : Visibility.Collapsed;
            EmptyActionButton.Visibility = filtering || noCurrentMatch ? Visibility.Visible : Visibility.Collapsed;
            EmptyActionButton.Content = filtering ? (hasQuery && !friendsOnly && !ratingFilter ? "清空搜索" : "清空筛选") : "打开配置向导";
            if (filtering)
            {
                EmptyText.Text = friendsOnly && !hasQuery ? "当前列表中没有 Steam 好友" : "没有匹配的队友";
                EmptySubText.Text = friendsOnly && !hasQuery
                    ? "好友列表自动从本机 Steam 读取；取消勾选「仅看 Steam 好友」可查看全部队友。"
                    : "试试更换关键词，或清空筛选条件。";
                return;
            }

            (EmptyText.Text, EmptySubText.Text) = _page switch
            {
                RosterPage.Current when noCurrentMatch => ("当前未进入 MvM 对局", "进入 mvm_ 地图后可查看实时队友。热键模式下，请在游戏内按配置的记录热键。"),
                RosterPage.Current => ("当前未发现真人队友", "有真人队友加入后，名单会在下一次状态更新时刷新。"),
                RosterPage.History => ("还没有已达标的对局", "任务通关、打过半数波次或达到计时门槛后，共玩的队友会出现在这里。"),
                RosterPage.Ratings => ("还没有队友评价", "可从名录选择队友评价，或导入已有的本地评价。"),
                _ => ($"{_selectedDay:yyyy-MM-dd} 没有对局记录", "可选择其他日期，或跳转至最近有记录的日期。")
            };
        }

        private void EmptyActionClick(object sender, RoutedEventArgs e)
        {
            if (SearchBox.Text.Trim().Length > 0 || FriendsOnlyBox.IsChecked == true || HasRatingFilters)
            {
                _changingPageOrDate = true;
                try
                {
                    SearchBox.Clear();
                    FriendsOnlyBox.IsChecked = false;
                    if (_page == RosterPage.Ratings)
                    {
                        TierFilterBox.SelectedIndex = 0;
                        LocalRatingOnlyBox.IsChecked = false;
                    }
                }
                finally { _changingPageOrDate = false; }
                _view.Refresh();
                UpdateCount();
                SearchBox.Focus();
            }
            else
            {
                OpenSetup(sender, e);
            }
        }

        private void GoToHistory(object sender, RoutedEventArgs e) =>
            PageTabs.SelectedItem = PageTabs.Items.OfType<ListBoxItem>().First(item => item.Tag is RosterPage.History);
    }
}

namespace Tf2MvmTracker.Views
{
    public enum RosterPage { Current, History, Daily, Ratings }
}
