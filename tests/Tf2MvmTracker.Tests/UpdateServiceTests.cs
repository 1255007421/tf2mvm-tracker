using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private static readonly byte[] ExecutableBytes = [(byte)'M', (byte)'Z', 17, 42];
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-update-tests-").FullName;

    [Theory]
    [InlineData("v1.5.0", "1.5.0")]
    [InlineData("1.6.0", "1.6.0")]
    [InlineData("1.6.0.0", "1.6.0.0")]
    [InlineData(" v1.6.0-rc1 ", "1.6.0")]
    [InlineData("V1.6.0-rc.1+abcdef", "1.6.0")]
    [InlineData("release-bad", null)]
    [InlineData("v1.2.3-", null)]
    [InlineData("9999999999.0.0", null)]
    [InlineData(null, null)]
    public void ParsesReleaseVersions(string? raw, string? expected)
    {
        Assert.Equal(expected is not null, UpdateService.TryParseVersion(raw, out var parsed));
        Assert.Equal(expected is null ? null : Version.Parse(expected), parsed);
    }

    [Theory]
    [InlineData("v1.5.0", "1.6.0-rc1", true)]
    [InlineData("v2.0.0", "v1.9.9", false)]
    [InlineData("v2.0.0", "v2.0.0-rc1", false)]
    [InlineData("2.0.0-rc1", "v2.0.0.0", true)]
    [InlineData("2.0.0-rc.9", "v2.0.0-rc.10", true)]
    [InlineData("2.0.0-rc.10", "v2.0.0-rc.9", false)]
    [InlineData("2.0.0-beta", "v2.0.0-rc", true)]
    [InlineData("2.0.0-2", "v2.0.0-alpha", true)]
    [InlineData("2.0.0-rc", "v2.0.0-rc.1", true)]
    [InlineData("2.0.0", "v2.0.0.0+build.42", false)]
    [InlineData("2.0.0", "v2.0.0.1", true)]
    [InlineData("2.0.0", "unrecognized", false)]
    public void ComparesNumericAndPrereleaseVersions(string current, string latest, bool newer) =>
        Assert.Equal(newer, UpdateService.IsNewerVersion(current, latest));

    [Fact]
    public void ParsesReleaseMetadataAndSelectsTheRequestedVariant()
    {
        const string json = """
            {
              "tag_name": "v2.1.0", "name": "Update 2.1", "body": "# Changes",
              "html_url": "https://github.com/ReiMariFOREVER225/tf2mvm-tracker/releases/tag/v2.1.0",
              "published_at": "2026-11-29T12:34:56Z",
              "assets": [
                {"name":"tf2-win-x64.zip","browser_download_url":"https://github.com/download/full.zip","size":58000000,"digest":"sha256:aabb"},
                {"name":"tf2-win-x64-lite.exe","browser_download_url":"https://github.com/download/lite.exe","size":2700000,"digest":null},
                {"name":"tf2-win-x64.exe","browser_download_url":"https://example.test/untrusted.exe","size":58000000}
              ]
            }
            """;
        var info = Assert.IsType<UpdateInfo>(UpdateService.ParseLatestRelease(json, "2.0.0", preferLiteAsset: false));
        Assert.Equal("v2.1.0", info.Tag);
        Assert.Equal("Update 2.1", info.Name);
        Assert.Equal("# Changes", info.ReleaseNotes);
        Assert.Equal("https://github.com/ReiMariFOREVER225/tf2mvm-tracker/releases/tag/v2.1.0", info.ReleaseUrl);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 12, 34, 56, TimeSpan.Zero), info.PublishedAt);
        Assert.Equal(new ReleaseAsset("tf2-win-x64.zip", "https://github.com/download/full.zip", 58000000, "sha256:aabb"), info.Asset);
        Assert.Equal("tf2-win-x64-lite.exe", UpdateService.ParseLatestRelease(json, "2.0.0", true)?.Asset?.Name);
        Assert.Null(UpdateService.ParseLatestRelease(json, "2.1.0", true));
        Assert.Throws<InvalidDataException>(() => UpdateService.ParseLatestRelease("""{"tag_name":"latest"}""", "2.0.0", true));
    }

    [Fact]
    public void MissingAssetsAndUntrustedPagesFallBackToTheRepositoryReleasePage()
    {
        const string json = """{"tag_name":"v2.1.0","html_url":"https://github.com.example.test/project/releases/latest"}""";
        var info = Assert.IsType<UpdateInfo>(UpdateService.ParseLatestRelease(json, "2.0.0", true));
        Assert.Equal(UpdateService.LatestReleasePage, info.ReleaseUrl);
        Assert.Equal("v2.1.0", info.Name);
        Assert.Null(info.Asset);
        Assert.Null(info.PublishedAt);
    }

    [Fact]
    public void SelectsExecutableForMatchingVariantAndFallsBackToSingleAsset()
    {
        var liteExe = new ReleaseAsset("Tf2MvmTracker-lite.exe", "", 0, null);
        var fullZip = new ReleaseAsset("Tf2MvmTracker-win-x64.zip", "", 0, null);
        var fullExe = new ReleaseAsset("Tf2MvmTracker-win-x64.EXE", "", 0, null);
        var hashFile = new ReleaseAsset("checksums.txt", "", 0, null);
        Assert.Equal(liteExe, UpdateService.SelectBestAsset([fullZip, liteExe], true));
        Assert.Equal(fullExe, UpdateService.SelectBestAsset([fullZip, liteExe, fullExe], false));
        Assert.Equal(liteExe, UpdateService.SelectBestAsset([hashFile, liteExe], false));
        Assert.Equal(fullZip, UpdateService.SelectBestAsset([fullZip], true));
        Assert.Null(UpdateService.SelectBestAsset([hashFile], true));
    }

    [Fact]
    public void DeterminesRunningVariantAndProtectsDotnetHost()
    {
        var published = Path.Combine(_directory, "Tf2MvmTracker.exe");
        File.WriteAllBytes(published, ExecutableBytes);
        Assert.True(UpdateService.CanSelfReplace(published));
        Assert.True(UpdateService.DetectIsLiteExecutable(published));
        using (var stream = File.OpenWrite(published))
            stream.SetLength(15 * 1024 * 1024);
        Assert.False(UpdateService.DetectIsLiteExecutable(published));

        var dotnet = Path.Combine(_directory, "DOTNET.exe");
        File.WriteAllBytes(dotnet, ExecutableBytes);
        Assert.False(UpdateService.CanSelfReplace(dotnet));
        Assert.False(UpdateService.DetectIsLiteExecutable(dotnet));
        Assert.False(UpdateService.CanSelfReplace("Tf2MvmTracker.exe"));
        Assert.False(UpdateService.CanSelfReplace(null));
    }

    [Fact]
    public void VerifiesSha256WithOrWithoutPrefix()
    {
        var path = Path.Combine(_directory, "fixture.exe");
        File.WriteAllBytes(path, ExecutableBytes);
        var digest = Convert.ToHexString(SHA256.HashData(ExecutableBytes));
        Assert.True(UpdateService.VerifySha256(path, null));
        Assert.True(UpdateService.VerifySha256(path, digest));
        Assert.True(UpdateService.VerifySha256(path, "sha256:" + digest.ToLowerInvariant()));
        Assert.False(UpdateService.VerifySha256(path, new string('0', 64)));
        Assert.False(UpdateService.VerifySha256(path, "sha256:invalid"));
    }

    [Fact]
    public void ExtractsOnlyTheExpectedExecutable()
    {
        var zip = CreateZip(("nested/Tf2MvmTracker.exe", ExecutableBytes), ("helper.exe", [77, 90]), ("notes.txt", [1]));
        var destination = Path.Combine(_directory, "staged");
        var exe = UpdateService.ExtractSafeExecutableFromZip(zip, destination);
        Assert.Equal(Path.Combine(destination, "Tf2MvmTracker.exe"), exe);
        Assert.Equal(ExecutableBytes, File.ReadAllBytes(exe));
        Assert.Single(Directory.GetFiles(destination));
    }

    [Theory]
    [InlineData("../outside.exe")]
    [InlineData(@"nested\..\..\outside.exe")]
    [InlineData("/outside.exe")]
    [InlineData("C:/outside.exe")]
    [InlineData(@"\\server\share\outside.exe")]
    public void RejectsArchiveTraversal(string entry)
    {
        var zip = CreateZip(("Tf2MvmTracker.exe", ExecutableBytes), (entry, ExecutableBytes));
        var destination = Path.Combine(_directory, "staged");
        Assert.Throws<InvalidDataException>(() => UpdateService.ExtractSafeExecutableFromZip(zip, destination));
        Assert.False(Directory.Exists(destination));
        Assert.False(File.Exists(Path.Combine(_directory, "outside.exe")));
    }

    [Fact]
    public void RejectsNonExecutablePayloadInZip()
    {
        var zip = CreateZip(("Tf2MvmTracker.exe", [0, 0, 0]));
        var destination = Path.Combine(_directory, "staged");
        Assert.Throws<InvalidDataException>(() => UpdateService.ExtractSafeExecutableFromZip(zip, destination));
        Assert.Empty(Directory.GetFiles(destination));
    }

    [Fact]
    public void GeneratesQuotedScriptWithWaitBackupRollbackAndCleanup()
    {
        var staged = Path.Combine(_directory, "空格 & 50% !", "new.exe");
        var target = Path.Combine(_directory, "Installed", "Tf2MvmTracker.exe");
        var script = UpdateService.BuildUpdaterScript(456, staged, target, true);
        Assert.Contains("DisableDelayedExpansion", script);
        Assert.Contains("Get-Process -Id 456", script);
        Assert.Contains("WaitForExit(120000)", script);
        Assert.Contains($"set \"staged={staged.Replace("%", "%%")}\"", script);
        Assert.Contains($"set \"target={target}\"", script);
        Assert.Contains("copy /b /y \"%target%\" \"%target%.bak\"", script);
        Assert.Contains("move /y \"%candidate%\" \"%target%\" >nul || goto rollback", script);
        Assert.Contains("copy /b /y \"%target%.bak\" \"%target%\"", script);
        Assert.Contains("start \"\" /d \"%targetDir%\" \"%target%\" --minimized", script);
        Assert.Contains("set \"TF2MVM_UPDATE_CLEANUP=%~f0\"", script);
        Assert.Contains("Remove-Item -LiteralPath $env:TF2MVM_UPDATE_CLEANUP", script);
        Assert.DoesNotContain("--minimized", UpdateService.BuildUpdaterScript(456, staged, target, false));
        Assert.Throws<ArgumentException>(() => UpdateService.BuildUpdaterScript(456, staged + "\"\r\n", target, true));
    }

    [Fact]
    public async Task OfflineCheckAndDownloadUseGitHubHeadersAndValidateEachRedirect()
    {
        var release = """
            {"tag_name":"v2.1.0","assets":[{"name":"tf2-lite.exe","size":4,"browser_download_url":"https://github.com/download/lite.exe"}]}
            """;
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.NotNull(request.RequestUri);
            var url = request.RequestUri;
            Assert.StartsWith("Tf2MvmTracker/", request.Headers.UserAgent.ToString());
            if (url.Host == "api.github.com")
            {
                Assert.Equal(UpdateService.ReleaseApi, url.AbsoluteUri);
                Assert.Equal("application/vnd.github+json", request.Headers.Accept.ToString());
                return new(HttpStatusCode.OK) { Content = new StringContent(release) };
            }
            if (url.Host == "github.com")
                return new(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://release-assets.githubusercontent.com/download/lite.exe") }
                };
            Assert.Equal("release-assets.githubusercontent.com", url.Host);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(ExecutableBytes) };
        }));
        var service = new UpdateService(client, Path.Combine(_directory, "tracker.exe"), Path.Combine(_directory, "updates"));
        var info = Assert.IsType<UpdateInfo>(await service.CheckForUpdatesAsync("2.0.0", CancellationToken.None));
        var path = await service.DownloadAndStageUpdateAsync(info, null, CancellationToken.None);
        Assert.Equal(ExecutableBytes, await File.ReadAllBytesAsync(path));
        Assert.Equal("v2.1.0", Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))));
    }

    [Fact]
    public async Task RetriesAProxyTunnelFailureWithAFreshDirectRequest()
    {
        HttpRequestMessage? failedRequest = null;
        var attempts = new List<string>();
        using var primary = new HttpClient(new StubHandler(request =>
        {
            failedRequest = request;
            attempts.Add("proxy");
            throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "Proxy tunnel failed", null,
                HttpStatusCode.BadGateway);
        }));
        using var direct = new HttpClient(new StubHandler(request =>
        {
            attempts.Add("direct");
            Assert.NotSame(failedRequest, request);
            Assert.Equal(UpdateService.ReleaseApi, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Tf2MvmTracker/2.1.3", request.Headers.UserAgent.ToString());
            Assert.Equal("application/vnd.github+json", request.Headers.Accept.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v2.1.4"}""") };
        }));
        var service = new UpdateService(primary, null, Path.Combine(_directory, "updates"), direct,
            new WebProxy("http://127.0.0.1:7897"));

        var update = Assert.IsType<UpdateInfo>(await service.CheckForUpdatesAsync("2.1.3", CancellationToken.None));

        Assert.Equal("v2.1.4", update.Tag);
        Assert.Equal(new[] { "proxy", "direct" }, attempts);
    }

    [Fact]
    public async Task LeavesConnectionFailuresUnretriedWhenTheDestinationBypassesTheProxy()
    {
        var error = new HttpRequestException(HttpRequestError.ConnectionError, "Connection failed");
        using var primary = new HttpClient(new StubHandler(_ => throw error));
        using var direct = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected direct request")));
        var proxy = new WebProxy("http://127.0.0.1:7897") { BypassList = [@"^https://api\.github\.com$"] };
        var service = new UpdateService(primary, null, Path.Combine(_directory, "updates"), direct, proxy);

        Assert.Same(error, await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.CheckForUpdatesAsync("2.1.3", CancellationToken.None)));
    }

    [Fact]
    public async Task StagesOnlyTheExecutableFromAVerifiedZipDownload()
    {
        var zip = CreateZip(("win-x64/Tf2MvmTracker.exe", ExecutableBytes), ("notes.txt", [1]));
        var payload = await File.ReadAllBytesAsync(zip);
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(payload));
        using var client = new HttpClient(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
        var service = new UpdateService(client, Path.Combine(_directory, "tracker.exe"), Path.Combine(_directory, "updates"));
        var asset = new ReleaseAsset("Tf2MvmTracker-win-x64.zip", "https://github.com/download/full.zip", payload.Length, digest);
        var info = new UpdateInfo("v2.1.0", "", "", UpdateService.LatestReleasePage, null, asset);
        var path = await service.DownloadAndStageUpdateAsync(info, null, CancellationToken.None);
        Assert.Equal(ExecutableBytes, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Theory]
    [InlineData("sha256:invalid")]
    [InlineData(null)]
    public async Task CleansUpAfterDigestOrExecutableValidationFails(string? digest)
    {
        byte[] invalid = [0, 0, 0];
        using var client = new HttpClient(new StubHandler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(invalid) }));
        var updates = Path.Combine(_directory, "updates");
        var service = new UpdateService(client, Path.Combine(_directory, "tracker.exe"), updates);
        var asset = new ReleaseAsset("Tf2MvmTracker.exe", "https://github.com/download/tracker.exe", invalid.Length, digest);
        var info = new UpdateInfo("v2.1.0", "", "", UpdateService.LatestReleasePage, null, asset);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAndStageUpdateAsync(info, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(updates, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("http://github.com/download.exe")]
    [InlineData("https://github.com.example.test/download.exe")]
    [InlineData("https://github.com@example.test/download.exe")]
    public async Task RejectsUntrustedRedirectWithoutMakingARequestToIt(string redirect)
    {
        var requests = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return new(HttpStatusCode.Found) { Headers = { Location = new Uri(redirect) } };
        }));
        var updates = Path.Combine(_directory, "updates");
        var service = new UpdateService(client, Path.Combine(_directory, "tracker.exe"), updates);
        var asset = new ReleaseAsset("lite.exe", "https://github.com/download.exe", 0, null);
        var info = new UpdateInfo("v2.1.0", "", "", UpdateService.LatestReleasePage, null, asset);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAndStageUpdateAsync(info, null, CancellationToken.None));
        Assert.Equal(1, requests);
        Assert.Empty(Directory.GetFiles(updates, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FallsBackToWebRedirectAndVerifiesSha256SumsWhenGitHubApiIsRateLimited()
    {
        var publishedExe = Path.Combine(_directory, "Tf2MvmTracker.exe");
        await File.WriteAllBytesAsync(publishedExe, ExecutableBytes);
        var zipPath = CreateZip(("Tf2MvmTracker.exe", ExecutableBytes));
        var payload = await File.ReadAllBytesAsync(zipPath);
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var checksums = $"0000000000000000000000000000000000000000000000000000000000000000  Tf2MvmTracker-v2.2.0-win-x64.zip\n{sha}  Tf2MvmTracker-v2.2.0-win-x64-lite.zip\n";

        using var client = new HttpClient(new StubHandler(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsoluteUri == UpdateService.ReleaseApi)
                return new(HttpStatusCode.Forbidden);
            if (url.AbsoluteUri == UpdateService.LatestReleasePage)
                return new(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://github.com/ReiMariFOREVER225/tf2mvm-tracker/releases/tag/v2.2.0") }
                };
            if (url.AbsolutePath.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent(checksums) };
            if (url.AbsolutePath.EndsWith("/Tf2MvmTracker-v2.2.0-win-x64-lite.zip", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            throw new InvalidOperationException("Unexpected URL: " + url);
        }));

        var service = new UpdateService(client, publishedExe, Path.Combine(_directory, "updates"));
        var info = Assert.IsType<UpdateInfo>(await service.CheckForUpdatesAsync("2.1.1", CancellationToken.None));
        Assert.Equal("v2.2.0", info.Tag);
        Assert.Equal("Tf2MvmTracker-v2.2.0-win-x64-lite.zip", info.Asset?.Name);
        Assert.Equal("sha256:" + sha, info.Asset?.Digest);

        var staged = await service.DownloadAndStageUpdateAsync(info, null, CancellationToken.None);
        Assert.Equal(ExecutableBytes, await File.ReadAllBytesAsync(staged));
    }

    [Fact]
    public async Task WebRedirectFallbackReturnsNullWithoutFetchingChecksumsWhenAlreadyCurrent()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            requests.Add(uri);
            if (uri == UpdateService.ReleaseApi)
                return new(HttpStatusCode.TooManyRequests);
            if (uri == UpdateService.LatestReleasePage)
                return new(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri("https://github.com/ReiMariFOREVER225/tf2mvm-tracker/releases/tag/v2.1.1") }
                };
            throw new InvalidOperationException("Should not fetch checksums when already current: " + uri);
        }));

        var service = new UpdateService(client, null, Path.Combine(_directory, "updates"));
        Assert.Null(await service.CheckForUpdatesAsync("2.1.1", CancellationToken.None));
        Assert.Equal([UpdateService.ReleaseApi, UpdateService.LatestReleasePage], requests);
    }

    private string CreateZip(params (string Name, byte[] Data)[] entries)
    {
        var path = Path.Combine(_directory, "fixture.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var entry = archive.CreateEntry(name).Open();
            entry.Write(data);
        }
        return path;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handle(request));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
