using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal enum CloudSyncStatus { Disabled, Current, Updated }

internal sealed record CloudSyncResult(CloudSyncStatus Status, CloudSyncState State)
{
    public string StatusText => Status switch
    {
        CloudSyncStatus.Updated => $"云端分级库已更新至 v{State.Version}（共 {State.EntryCount} 条）",
        CloudSyncStatus.Current => $"云端分级库已是最新版本（v{State.Version}）",
        _ => ""
    };
}

internal sealed class CloudTierSyncService
{
    internal const int VoteBatchLimit = 5000;
    internal const string NoVotingRole = "当前账号尚未获得云端评价身份，仅支持同步云端分级库，请联系管理员授衔";
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly JsonSerializerOptions JsonOptions = new(RatingTransferService.JsonOptions)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter<CloudVoteDirection>(allowIntegerValues: false) }
    };
    private readonly StorageService _storage;
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public CloudTierSyncService(StorageService storage, HttpClient? client = null, TimeProvider? clock = null)
    {
        _storage = storage;
        _client = client ?? SharedClient;
        _clock = clock ?? TimeProvider.System;
    }

    private sealed record TierMeta([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] int Count);
    private sealed record TierSnapshot([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] IReadOnlyList<CloudRating> Items);
    public static bool TryNormalizeServerUrl(string? raw, out Uri? address)
    {
        address = null;
        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;
        address = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public async Task<CloudSyncResult> SyncIfNeededAsync(AppConfig config, CancellationToken ct,
        bool manual = false, bool forceSnapshot = false)
    {
        if (!config.EnableCloudTierSync && !manual)
            return new(CloudSyncStatus.Disabled, _storage.ReadCloudSyncState());
        var server = GetServer(config.CloudServerUrl);
        var token = ConfigStore.ReadSecret(config.ProtectedCloudApiToken);
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await WithTimeoutAsync(async requestToken =>
            {
                var meta = await CallAsync<TierMeta>(CreateRequest(HttpMethod.Get, new Uri(server, "api/tiers/meta"), token),
                    requestToken).ConfigureAwait(false);
                if (meta.Version < 0 || meta.Count < 0)
                    throw new InvalidDataException("云端返回了无效的分级库版本信息。");
                var local = _storage.ReadCloudSyncState();
                var metaTime = meta.UpdatedAt.ToUnixTimeMilliseconds();
                if (!forceSnapshot && local.ServerUrl == server.AbsoluteUri &&
                    local.CloudUpdatedAt?.ToUnixTimeMilliseconds() == metaTime && (local.EntryCount > 0 || meta.Count == 0))
                {
                    requestToken.ThrowIfCancellationRequested();
                    _storage.RecordCloudCheck(_clock.GetUtcNow());
                    return new CloudSyncResult(CloudSyncStatus.Current, _storage.ReadCloudSyncState());
                }

                var snapshot = await CallAsync<TierSnapshot>(CreateRequest(HttpMethod.Get, new Uri(server, "api/tiers/snapshot"), token),
                    requestToken).ConfigureAwait(false);
                if (snapshot.Version < 0 || snapshot.Items is null ||
                    (snapshot.UpdatedAt.ToUnixTimeMilliseconds() == metaTime && snapshot.Items.Count != meta.Count) ||
                    snapshot.Items.Any(item => item is null || !SteamIdentity.IsIndividualSteamId64(item.SteamId64) ||
                        PlayerTierHelper.RiskPriority(item.Tier) == 0 || item.VoteCount < 0 || item.PositiveWeight < 0 ||
                        item.NegativeWeight < 0 || !double.IsFinite(item.PositiveWeight) ||
                        !double.IsFinite(item.NegativeWeight) || !double.IsFinite(item.NetScore)))
                    throw new InvalidDataException("云端返回了不完整或无效的分级快照。");
                requestToken.ThrowIfCancellationRequested();
                _storage.ApplyCloudSnapshot(snapshot.Version, snapshot.UpdatedAt, _clock.GetUtcNow(), server.AbsoluteUri, snapshot.Items);
                return new CloudSyncResult(CloudSyncStatus.Updated, _storage.ReadCloudSyncState());
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<CloudClientIdentity> GetClientMeAsync(string cloudServerUrl, string apiToken, CancellationToken ct)
    {
        var url = new Uri(GetServer(cloudServerUrl), "api/client/me");
        var identity = await WithTimeoutAsync(token => CallAsync<CloudClientIdentity>(
            CreateRequest(HttpMethod.Get, url, apiToken, requireToken: true), token), ct).ConfigureAwait(false);
        if (identity.Id <= 0 || string.IsNullOrWhiteSpace(identity.Username) ||
            string.IsNullOrWhiteSpace(identity.DisplayName) || identity.Roles is null ||
            identity.Roles.Any(string.IsNullOrWhiteSpace) ||
            identity.SteamId64 is { } steamId && !SteamIdentity.IsIndividualSteamId64(steamId))
            throw new InvalidDataException("云端返回了无效的账号身份。");
        return identity;
    }

    public Task<CloudVoteResult> SubmitCloudVoteAsync(string cloudServerUrl, string apiToken, CloudVoteRequest vote,
        CancellationToken ct)
    {
        ValidateVote(vote);
        var request = CreateRequest(HttpMethod.Post, new Uri(GetServer(cloudServerUrl), "api/client/votes"), apiToken,
            requireToken: true);
        request.Content = JsonContent.Create(vote, options: JsonOptions);
        return SendVoteAsync(request, ct);
    }

    public async Task<CloudBatchVoteResult> SubmitCloudVoteBatchAsync(string cloudServerUrl, string apiToken,
        IReadOnlyList<CloudVoteRequest> items, CancellationToken ct)
    {
        if (items.Count is < 1 or > VoteBatchLimit)
            throw new InvalidOperationException($"请提交 1 至 {VoteBatchLimit} 条评价。");

        var steamIds = new HashSet<long>();
        foreach (var vote in items)
        {
            ValidateVote(vote);
            if (!steamIds.Add(vote.SteamId64))
                throw new InvalidOperationException("批量评价不能包含重复的 SteamID64。");
        }

        var request = CreateRequest(HttpMethod.Post, new Uri(GetServer(cloudServerUrl), "api/client/votes/batch"), apiToken,
            requireToken: true);
        request.Content = JsonContent.Create(new { items }, options: JsonOptions);
        var result = await WithTimeoutAsync(token => CallAsync<CloudBatchVoteResult>(request, token), ct).ConfigureAwait(false);
        return result.Submitted == items.Count && result.Version >= 0
            ? result : throw new InvalidDataException("云端返回了无效的批量评价数量或版本。");
    }

    internal static CloudVoteRequest[] MapLocalRatingsToCloudVotes(IEnumerable<LocalRating> ratings,
        IReadOnlySet<PlayerTier> selectedTiers, int negativeObservationDays, IReadOnlySet<long>? excludedSteamIds = null) =>
        ratings.Where(rating => PlayerTierHelper.IsLocalTier(rating.Tier) && selectedTiers.Contains(rating.Tier)
                && (excludedSteamIds is null || !excludedSteamIds.Contains(rating.SteamId64)))
            .Select(rating => rating.Tier == PlayerTier.Green
                ? new CloudVoteRequest(rating.SteamId64, rating.Nickname, CloudVoteDirection.Positive, rating.Reason, null)
                : new CloudVoteRequest(rating.SteamId64, rating.Nickname, CloudVoteDirection.Negative, rating.Reason, negativeObservationDays))
            .ToArray();

    public Task<CloudVoteResult> RevokeCloudVoteAsync(string cloudServerUrl, string apiToken, long steamId64,
        CancellationToken ct)
    {
        ValidatePlayer(steamId64);
        var path = "api/client/votes/" + steamId64.ToString(CultureInfo.InvariantCulture);
        return SendVoteAsync(CreateRequest(HttpMethod.Delete, new Uri(GetServer(cloudServerUrl), path), apiToken,
            requireToken: true), ct);
    }

    private static void ValidatePlayer(long steamId64)
    {
        if (!SteamIdentity.IsIndividualSteamId64(steamId64))
            throw new InvalidOperationException("云端评价需要有效的队友 SteamID64。");
    }

    private static void ValidateVote(CloudVoteRequest vote)
    {
        ValidatePlayer(vote.SteamId64);
        if (!Enum.IsDefined(vote.Direction) || vote.ExpiresInDays is not (null or 0) &&
            (vote.Direction != CloudVoteDirection.Negative || vote.ExpiresInDays is not (30 or 90 or 180)))
            throw new InvalidOperationException("请选择有效的评价方向。负面观察期可选永久、30、90 或 180 天。");
    }

    private async Task<CloudVoteResult> SendVoteAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var result = await WithTimeoutAsync(token => CallAsync<CloudVoteResult>(request, token), ct).ConfigureAwait(false);
        return result.Version >= 0 ? result : throw new InvalidDataException("云端返回了无效的评价版本。");
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri url, string apiToken, bool requireToken = false)
    {
        var token = apiToken.Trim();
        if (requireToken && token.Length == 0)
            throw new InvalidOperationException("请在「预警与云端设置」填写访问令牌。");
        if (token.Any(char.IsControl))
            throw new InvalidOperationException("访问令牌不能包含控制字符。");
        var request = new HttpRequestMessage(method, url);
        if (token.Length > 0)
            request.Headers.Add("X-Api-Token", token);
        return request;
    }

    private static async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> send, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await send(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接云端服务超时。");
        }
    }

    private static Uri GetServer(string? serverUrl) => TryNormalizeServerUrl(serverUrl, out var server) ?
        server! : throw new InvalidOperationException("请在「预警与云端设置」填写有效的 HTTP 或 HTTPS 服务地址。");

    internal static bool IsCloudError(Exception ex) => ex is HttpRequestException or TimeoutException or IOException or
        InvalidDataException or JsonException or SqliteException or InvalidOperationException or CryptographicException or FormatException;

    private async Task<T> CallAsync<T>(HttpRequestMessage request, CancellationToken ct) where T : class
    {
        using (request)
        using (var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new HttpRequestException("云端访问令牌无效或缺失，请在「预警与云端设置」重新填写令牌。",
                    null, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.Forbidden && request.Method != HttpMethod.Get)
                throw new HttpRequestException(NoVotingRole, null, response.StatusCode);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("云端返回了空响应。");
        }
    }
}
