using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed partial class UpdateService
{
    public const string Repository = "ReiMariFOREVER225/tf2mvm-tracker";
    public const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string LatestReleasePage = "https://github.com/" + Repository + "/releases/latest";

    private const int LiteSizeLimit = 15 * 1024 * 1024;
    private const long MaximumAssetBytes = 512L * 1024 * 1024;
    private const string ExecutableName = "Tf2MvmTracker.exe";
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly HttpClient _client;
    private readonly string? _processPath;
    private readonly string _updatesDirectory;

    public UpdateService() : this(SharedClient, Environment.ProcessPath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tf2MvmTracker", "updates"))
    {
    }

    internal UpdateService(HttpClient client, string? processPath, string updatesDirectory)
    {
        _client = client;
        _processPath = processPath;
        _updatesDirectory = updatesDirectory;
    }

    [GeneratedRegex(@"^[vV]?(?<number>[0-9]+(?:\.[0-9]+){1,3})(?:-(?<pre>[0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?(?:\+[0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    public static bool TryParseVersion(string? raw, out Version? version)
    {
        var match = VersionPattern().Match(raw?.Trim() ?? "");
        return Version.TryParse(match.Groups["number"].Value, out version);
    }

    public static bool IsNewerVersion(string currentVersion, string latestTag)
    {
        if (!TryParseVersion(currentVersion, out var current) || !TryParseVersion(latestTag, out var latest))
            return false;

        static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        var comparison = Normalize(latest!).CompareTo(Normalize(current!));
        if (comparison != 0)
            return comparison > 0;

        var latestPre = VersionPattern().Match(latestTag.Trim()).Groups["pre"].Value;
        var currentPre = VersionPattern().Match(currentVersion.Trim()).Groups["pre"].Value;
        if (latestPre.Length == 0 || currentPre.Length == 0)
            return latestPre.Length == 0 && currentPre.Length != 0;

        var latestParts = latestPre.Split('.');
        var currentParts = currentPre.Split('.');
        for (var i = 0; i < Math.Min(latestParts.Length, currentParts.Length); i++)
        {
            comparison = ComparePrereleasePart(latestParts[i], currentParts[i]);
            if (comparison != 0)
                return comparison > 0;
        }
        return latestParts.Length > currentParts.Length;
    }

    private static int ComparePrereleasePart(string left, string right)
    {
        var leftIsNumeric = left.All(char.IsAsciiDigit);
        var rightIsNumeric = right.All(char.IsAsciiDigit);
        if (leftIsNumeric != rightIsNumeric)
            return leftIsNumeric ? -1 : 1;
        if (leftIsNumeric)
        {
            left = left.TrimStart('0');
            right = right.TrimStart('0');
            if (left.Length != right.Length)
                return left.Length.CompareTo(right.Length);
        }
        return string.CompareOrdinal(left, right);
    }

    public static UpdateInfo? ParseLatestRelease(string json, string currentVersion, bool preferLiteAsset)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        var tag = ReadString(release, "tag_name")?.Trim();
        if (tag is null || !TryParseVersion(tag, out _))
            throw new InvalidDataException("GitHub 返回了无法识别的版本号。");
        if (!IsNewerVersion(currentVersion, tag))
            return null;

        var assets = new List<ReleaseAsset>();
        if (release.TryGetProperty("assets", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var name = ReadString(item, "name");
                var url = ReadString(item, "browser_download_url");
                if (string.IsNullOrWhiteSpace(name) || !Uri.TryCreate(url, UriKind.Absolute, out var assetUri)
                    || !IsGitHubUri(assetUri))
                    continue;
                var size = item.TryGetProperty("size", out var bytes) && bytes.ValueKind == JsonValueKind.Number
                    && bytes.TryGetInt64(out var length) ? length : 0;
                assets.Add(new(name, url!, size, ReadString(item, "digest")));
            }
        }

        var releaseUrl = ReadString(release, "html_url");
        if (!Uri.TryCreate(releaseUrl, UriKind.Absolute, out var page) || !IsGitHubUri(page) ||
            !page.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !page.AbsolutePath.StartsWith("/" + Repository + "/releases/", StringComparison.OrdinalIgnoreCase))
            releaseUrl = LatestReleasePage;

        var published = DateTimeOffset.TryParse(ReadString(release, "published_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? (DateTimeOffset?)date : null;
        var title = ReadString(release, "name");
        return new(tag, string.IsNullOrWhiteSpace(title) ? tag : title, ReadString(release, "body") ?? "",
            releaseUrl!, published, SelectBestAsset(assets, preferLiteAsset));
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static ReleaseAsset? SelectBestAsset(IReadOnlyList<ReleaseAsset> assets, bool preferLiteAsset) =>
        assets.Where(asset => IsExe(asset.Name) || IsZip(asset.Name))
            .OrderByDescending(asset => asset.Name.Contains("lite", StringComparison.OrdinalIgnoreCase) == preferLiteAsset)
            .ThenByDescending(asset => asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(asset => IsExe(asset.Name))
            .FirstOrDefault();

    public static bool CanSelfReplace(string? processPath) =>
        !string.IsNullOrWhiteSpace(processPath) && Path.IsPathFullyQualified(processPath) && IsExe(processPath)
        && !AutoStartService.IsDevelopmentHost(processPath);

    public static bool DetectIsLiteExecutable(string? processPath)
    {
        if (!CanSelfReplace(processPath))
            return false;
        try { return new FileInfo(processPath!).Length < LiteSizeLimit; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsExe(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    private static bool IsZip(string name) => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public async Task<UpdateInfo?> CheckForUpdatesAsync(string currentVersion, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var preferLite = DetectIsLiteExecutable(_processPath);
        try
        {
            try
            {
                using var response = await GetAsync(new Uri(ReleaseApi), currentVersion, githubApi: true, timeout.Token)
                    .ConfigureAwait(false);
                var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return ParseLatestRelease(json, currentVersion, preferLite);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return await CheckViaWebRedirectAsync(currentVersion, preferLite, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接 GitHub 超时。");
        }
    }

    internal static string? ParseSha256Sums(string content, string assetName)
    {
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length < 66)
                continue;
            var hash = line[..64];
            if (!hash.All(Uri.IsHexDigit) || !char.IsWhiteSpace(line[64]))
                continue;
            var name = line[65..].TrimStart().TrimStart('*');
            if (name.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                return "sha256:" + hash.ToLowerInvariant();
        }
        return null;
    }

    private async Task<UpdateInfo?> CheckViaWebRedirectAsync(string currentVersion, bool preferLiteAsset, CancellationToken ct)
    {
        var tag = await ResolveLatestTagViaRedirectAsync(currentVersion, ct).ConfigureAwait(false);
        if (!IsNewerVersion(currentVersion, tag))
            return null;

        var escapedTag = Uri.EscapeDataString(tag);
        var assetName = preferLiteAsset
            ? $"Tf2MvmTracker-{tag}-win-x64-lite.zip"
            : $"Tf2MvmTracker-{tag}-win-x64.zip";
        var downloadUrl = $"https://github.com/{Repository}/releases/download/{escapedTag}/{Uri.EscapeDataString(assetName)}";
        var digest = await TryReadDigestFromChecksumsAsync(escapedTag, assetName, currentVersion, ct).ConfigureAwait(false);
        var releaseUrl = $"https://github.com/{Repository}/releases/tag/{escapedTag}";
        var notes = $"GitHub API 触发访问限流，已通过网页通道检测到新版本 {tag}。完整更新说明可点击打开 Release 页面查看。";
        return new(tag, tag, notes, releaseUrl, null, new ReleaseAsset(assetName, downloadUrl, 0, digest));
    }

    private async Task<string> ResolveLatestTagViaRedirectAsync(string currentVersion, CancellationToken ct)
    {
        const string prefix = "/" + Repository + "/releases/tag/";
        var url = new Uri(LatestReleasePage);
        var agentVersion = TryParseVersion(currentVersion, out _) ? currentVersion.Trim() : "unknown";
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!IsGitHubUri(url))
                throw new InvalidDataException("GitHub 将更新请求重定向到了不受信任的地址。");
            if (url.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                url.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rawTag = Uri.UnescapeDataString(url.AbsolutePath[prefix.Length..]).Trim('/');
                if (TryParseVersion(rawTag, out _))
                    return rawTag;
                throw new InvalidDataException("GitHub 返回了无法识别的版本号。");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"Tf2MvmTracker/{agentVersion}");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                url = new Uri(url, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            throw new InvalidDataException("无法从 GitHub Release 页面解析最新版本号。");
        }
        throw new HttpRequestException("GitHub 更新请求跳转次数过多。");
    }

    private async Task<string?> TryReadDigestFromChecksumsAsync(string escapedTag, string assetName, string currentVersion, CancellationToken ct)
    {
        var checksumsUrl = new Uri($"https://github.com/{Repository}/releases/download/{escapedTag}/SHA256SUMS.txt");
        try
        {
            using var response = await GetAsync(checksumsUrl, currentVersion, githubApi: false, ct).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[64 * 1024 + 1];
            int total = 0, read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false)) > 0)
                total += read;
            if (total >= buffer.Length)
                throw new InvalidDataException("校验文件超出大小限制。");
            var text = Encoding.UTF8.GetString(buffer, 0, total);
            return ParseSha256Sums(text, assetName);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<string> DownloadAndStageUpdateAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct)
    {
        if (!CanSelfReplace(_processPath))
            throw new InvalidOperationException("开发模式无法替换程序，请使用发布版或前往 Release 页面。");
        if (info.Asset is not { } asset || (!IsExe(asset.Name) && !IsZip(asset.Name)))
            throw new InvalidOperationException("此版本未提供适用的 Windows 更新文件。");
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var url) || !IsGitHubUri(url))
            throw new InvalidDataException("更新下载地址必须使用 GitHub 的 HTTPS 连接。");

        var tag = Regex.Replace(info.Tag, @"[^0-9a-zA-Z._-]", "_").Trim('.');
        if (tag.Length == 0)
            throw new InvalidDataException("更新版本号无效。");
        var directory = Path.Combine(_updatesDirectory, tag, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var downloaded = Path.Combine(directory, IsZip(asset.Name) ? "update.zip" : ExecutableName);
        try
        {
            using var response = await GetAsync(url, info.Tag, githubApi: false, ct).ConfigureAwait(false);
            var total = asset.Size > 0 ? asset.Size : response.Content.Headers.ContentLength;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(downloaded, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > MaximumAssetBytes || received > total)
                        throw new InvalidDataException("更新文件超过声明大小或下载上限。");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (total > 0)
                        progress?.Report((double)received / total.Value);
                }
                if (total.HasValue && received != total.Value)
                    throw new InvalidDataException("更新文件大小与声明不符。");
            }

            ct.ThrowIfCancellationRequested();
            if (!VerifySha256(downloaded, asset.Digest))
                throw new InvalidDataException("更新文件的 SHA-256 校验失败。");

            var staged = downloaded;
            if (IsZip(asset.Name))
            {
                staged = ExtractSafeExecutableFromZip(downloaded, directory);
                File.Delete(downloaded);
            }
            else
                RequireExecutable(staged);
            ct.ThrowIfCancellationRequested();
            progress?.Report(1);
            return staged;
        }
        catch
        {
            foreach (var file in Directory.EnumerateFiles(directory))
                File.Delete(file);
            Directory.Delete(directory);
            throw;
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, string version, bool githubApi, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!IsGitHubUri(url))
                throw new InvalidDataException("GitHub 将更新请求重定向到了不受信任的地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var agentVersion = TryParseVersion(version, out _) ? version.Trim() : "unknown";
            request.Headers.UserAgent.ParseAdd($"Tf2MvmTracker/{agentVersion}");
            if (githubApi)
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                    && response.Headers.Location is { } location)
                {
                    url = new Uri(url, location);
                    continue;
                }
                response.EnsureSuccessStatusCode();
            }
        }
        throw new HttpRequestException("GitHub 更新请求跳转次数过多。");
    }

    private static bool IsGitHubUri(Uri uri)
    {
        var host = uri.IdnHost;
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));
    }

    public static bool VerifySha256(string filePath, string? expectedDigest)
    {
        if (string.IsNullOrWhiteSpace(expectedDigest))
            return true;
        var expected = expectedDigest.Trim();
        if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            expected = expected["sha256:".Length..].Trim();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            return false;
        using var file = File.OpenRead(filePath);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(expected));
    }

    public static string ExtractSafeExecutableFromZip(string zipPath, string destinationDir)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var executables = new List<ZipArchiveEntry>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains(".."))
                throw new InvalidDataException("更新 ZIP 包含无效路径。");
            if (IsExe(name))
                executables.Add(entry);
        }

        var matching = executables.Where(entry => EntryName(entry).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase)).ToList();
        var candidates = matching.Count > 0 ? matching : executables;
        if (candidates.Count != 1)
            throw new InvalidDataException("更新 ZIP 中无法唯一确定程序文件。");
        var executable = candidates[0];
        if (executable.Length is < 2 or > MaximumAssetBytes)
            throw new InvalidDataException("更新 ZIP 中的程序文件大小无效。");
        Directory.CreateDirectory(destinationDir);
        // Use the app's filename instead of constructing any path from the archive.
        var outputPath = Path.Combine(Path.GetFullPath(destinationDir), ExecutableName);
        using var input = executable.Open();
        if (input.ReadByte() != 'M' || input.ReadByte() != 'Z')
            throw new InvalidDataException("更新文件不是有效的 Windows 可执行程序。");
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
        output.WriteByte((byte)'M');
        output.WriteByte((byte)'Z');
        var buffer = new byte[81920];
        long extracted = 2;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            extracted += read;
            if (extracted > executable.Length)
                throw new InvalidDataException("更新 ZIP 中的程序文件超出声明大小。");
            output.Write(buffer, 0, read);
        }
        if (extracted != executable.Length)
            throw new InvalidDataException("更新 ZIP 中的程序文件不完整。");
        return outputPath;
    }

    private static string EntryName(ZipArchiveEntry entry) =>
        entry.FullName.Replace('\\', '/').Split('/')[^1];

    private static void RequireExecutable(string path)
    {
        using var file = File.OpenRead(path);
        if (file.ReadByte() != 'M' || file.ReadByte() != 'Z')
            throw new InvalidDataException("更新文件不是有效的 Windows 可执行程序。");
    }

    public static string BuildUpdaterScript(int waitPid, string stagedExePath, string targetExePath, bool restartMinimized)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(waitPid);
        var staged = PathForBatch(stagedExePath);
        var target = PathForBatch(targetExePath);
        if (string.Equals(stagedExePath, targetExePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("更新文件必须位于单独的暂存路径。", nameof(stagedExePath));
        var targetDir = PathForBatch(Path.GetDirectoryName(targetExePath)!);
        var candidate = target + "." + Guid.NewGuid().ToString("N") + ".update";
        var args = restartMinimized ? " --minimized" : "";
        var pid = waitPid.ToString(CultureInfo.InvariantCulture);

        return $$"""
            @echo off
            setlocal EnableExtensions DisableDelayedExpansion
            "%SystemRoot%\System32\chcp.com" 65001 >nul
            set "staged={{staged}}"
            set "target={{target}}"
            set "targetDir={{targetDir}}"
            set "candidate={{candidate}}"
            "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$p = Get-Process -Id {{pid}} -ErrorAction SilentlyContinue; if ($null -eq $p -or $p.WaitForExit(120000)) { exit 0 }; exit 1" >nul
            if errorlevel 1 goto failed
            if not exist "%target%" goto failed
            copy /b /y "%staged%" "%candidate%" >nul || goto restartOld
            copy /b /y "%target%" "%target%.bak" >nul || goto restartOld
            move /y "%candidate%" "%target%" >nul || goto rollback
            start "" /d "%targetDir%" "%target%"{{args}}
            if errorlevel 1 goto rollback
            del /q "%staged%" >nul 2>&1
            set "result=0"
            goto cleanup
            :rollback
            copy /b /y "%target%.bak" "%target%" >nul || goto failed
            :restartOld
            start "" /d "%targetDir%" "%target%"{{args}}
            :failed
            set "result=1"
            :cleanup
            if exist "%candidate%" del /q "%candidate%" >nul 2>&1
            set "TF2MVM_UPDATE_CLEANUP=%~f0"
            start "" /b "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "Start-Sleep -Milliseconds 500; Remove-Item -LiteralPath $env:TF2MVM_UPDATE_CLEANUP -ErrorAction SilentlyContinue" >nul 2>&1
            exit /b %result%
            """.ReplaceLineEndings("\r\n") + "\r\n";
    }

    private static string PathForBatch(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(c => c is '"' or '\r' or '\n' or '\0'))
            throw new ArgumentException("更新脚本需要有效的绝对路径。", nameof(path));
        return path.Replace("%", "%%", StringComparison.Ordinal);
    }

    public void StartUpdater(string stagedExePath, bool restartMinimized)
    {
        if (!CanSelfReplace(_processPath))
            throw new InvalidOperationException("开发模式无法原地安装更新。");
        var script = BuildUpdaterScript(Environment.ProcessId, stagedExePath, _processPath!, restartMinimized);
        var scriptPath = Path.Combine(Path.GetDirectoryName(stagedExePath)!, "install-update.cmd");
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // The environment variable expands once, so percent signs in the script path stay literal.
        var cmd = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /v:off /s /c \"\"%TF2MVM_UPDATE_SCRIPT%\"\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        cmd.Environment["TF2MVM_UPDATE_SCRIPT"] = scriptPath;
        using var process = Process.Start(cmd) ?? throw new InvalidOperationException("无法启动更新脚本。");
    }
}
