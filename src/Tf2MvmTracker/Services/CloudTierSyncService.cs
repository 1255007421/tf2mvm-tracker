using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly JsonSerializerOptions JsonOptions = new(RatingTransferService.JsonOptions) { WriteIndented = false };
    private readonly StorageService _storage;
    private readonly HttpClient _client;

    public CloudTierSyncService(StorageService storage, HttpClient? client = null)
    {
        _storage = storage;
        _client = client ?? SharedClient;
    }

    private sealed record TierMeta([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] int Count);
    private sealed record TierSnapshot([property: JsonRequired] long Version, [property: JsonRequired] DateTimeOffset UpdatedAt,
        [property: JsonRequired] IReadOnlyList<CloudRating> Items);
    private sealed record SightingRequest(long ReporterSteamId64, IReadOnlyList<SightingEntry> Entries);

    public static bool TryNormalizeServerUrl(string? raw, out Uri? address)
    {
        address = null;
        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;
        address = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public async Task<CloudSyncResult> SyncIfNeededAsync(AppConfig config, CancellationToken ct, bool manual = false)
    {
        var local = _storage.ReadCloudSyncState();
        if (!config.EnableCloudTierSync && !manual)
            return new(CloudSyncStatus.Disabled, local);
        var server = GetServer(config.CloudServerUrl);
        var token = string.IsNullOrEmpty(config.ProtectedCloudApiToken) ? "" : ConfigStore.ReadSecret(config.ProtectedCloudApiToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var meta = await CallAsync<TierMeta>(CreateGet(new Uri(server, "api/tiers/meta"), token),
                timeout.Token).ConfigureAwait(false);
            if (meta.Version < 0 || meta.Count < 0)
                throw new InvalidDataException("云端返回了无效的分级库版本信息。");
            local = _storage.ReadCloudSyncState();
            if (meta.Version <= local.Version && !(local.Version == 0 && meta.Count > 0))
                return new(CloudSyncStatus.Current, local);
            var snapshot = await CallAsync<TierSnapshot>(CreateGet(new Uri(server, "api/tiers/snapshot"), token),
                timeout.Token).ConfigureAwait(false);
            if (snapshot.Version < meta.Version || snapshot.Items is null ||
                (snapshot.Version == meta.Version && snapshot.Items.Count != meta.Count) || snapshot.Items.Any(item =>
                    item is null || !SteamIdentity.IsIndividualSteamId64(item.SteamId64) || PlayerTierHelper.RiskPriority(item.Tier) == 0 ||
                    item.VoteCount < 0 || item.PositiveWeight < 0 || item.NegativeWeight < 0 ||
                    !double.IsFinite(item.PositiveWeight) || !double.IsFinite(item.NegativeWeight) || !double.IsFinite(item.NetScore)))
                throw new InvalidDataException("云端返回了不完整或无效的分级快照。");
            timeout.Token.ThrowIfCancellationRequested();
            var updated = _storage.ApplyCloudSnapshot(snapshot.Version, DateTimeOffset.UtcNow, snapshot.Items);
            return new(updated ? CloudSyncStatus.Updated : CloudSyncStatus.Current, _storage.ReadCloudSyncState());
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接云端服务超时。");
        }
    }

    public IReadOnlyList<SightingEntry> PrepareSightings(CurrentMatch? match, long reporter, long? onlyPlayer = null)
    {
        var encounters = _storage.ReadSightings(onlyPlayer);
        var entries = new List<(long? SessionId, SightingEntry Entry)>();
        if (match is not null && match.Map.StartsWith("mvm_", StringComparison.OrdinalIgnoreCase))
        {
            var live = match.Players.Where(player => player.SteamId64 != reporter && SteamIdentity.IsIndividualSteamId64(player.SteamId64)
                && (onlyPlayer is null || player.SteamId64 == onlyPlayer)).ToList();
            var ratings = _storage.ReadRatingMap(live.Select(player => player.SteamId64));
            foreach (var player in live)
            {
                var local = ratings.GetValueOrDefault(player.SteamId64)?.Local;
                entries.Add((match.SessionId, new(player.SteamId64, player.Nickname, match.Map, match.Mission,
                    string.IsNullOrWhiteSpace(match.ServerName) ? match.ServerKey : match.ServerName,
                    player.LastSeen, local?.Tier, local?.Reason ?? "")));
            }
        }
        entries.AddRange(encounters.Where(item => item.Entry.SteamId64 != reporter).Select(item => ((long?)item.SessionId, item.Entry)));
        var unique = entries.DistinctBy(item => (item.SessionId, item.Entry.SteamId64)).Select(item => item.Entry);
        return onlyPlayer is null ? unique.ToList() : unique.OrderByDescending(entry => entry.SeenAt).Take(1).ToList();
    }

    public async Task<SightingUploadResult> UploadSightingsAsync(string cloudServerUrl, string apiToken,
        long reporterSteamId64, IReadOnlyList<SightingEntry> entries, CancellationToken ct)
    {
        var server = GetServer(cloudServerUrl);
        if (!SteamIdentity.IsIndividualSteamId64(reporterSteamId64))
            throw new InvalidOperationException("请在配置向导填写有效的本人 SteamID64。");
        if (entries.Count == 0)
            throw new InvalidOperationException("没有可上传的真实 MvM 对局记录。");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server, "api/client/sightings"))
        {
            Content = JsonContent.Create(new SightingRequest(reporterSteamId64, entries), options: JsonOptions)
        };
        if (apiToken.Length > 0)
            request.Headers.Add("X-Api-Token", apiToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var result = await CallAsync<SightingUploadResult>(request, timeout.Token).ConfigureAwait(false);
            if (result.Accepted < 0 || result.Skipped < 0)
                throw new InvalidDataException("云端返回了无效的上传结果。");
            return result;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接云端服务超时。");
        }
    }

    private static HttpRequestMessage CreateGet(Uri url, string apiToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (apiToken.Length > 0)
            request.Headers.Add("X-Api-Token", apiToken);
        return request;
    }

    private static Uri GetServer(string? serverUrl) => TryNormalizeServerUrl(serverUrl, out var server) ?
        server! : throw new InvalidOperationException("请在预警与云端设置中填写有效的 HTTP 或 HTTPS 服务地址。");

    private async Task<T> CallAsync<T>(HttpRequestMessage request, CancellationToken ct) where T : class
    {
        using (request)
        using (var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("云端返回了空响应。");
        }
    }
}
