namespace Tf2MvmTracker.Models;

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Digest);

public sealed record UpdateInfo(string Tag, string Name, string ReleaseNotes, string ReleaseUrl,
    DateTimeOffset? PublishedAt, ReleaseAsset? Asset);
