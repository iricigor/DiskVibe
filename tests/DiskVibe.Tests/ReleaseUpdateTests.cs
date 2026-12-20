using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace DiskVibe.Tests;

public sealed class ReleaseUpdateTests
{
    private static readonly byte[] Installer = [1, 2, 3, 4];
    private static string Digest => "sha256:" + Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant();

    private static string ReleaseJson(string tag = "v0.1.71", string? digest = null,
        string download = "https://github.com/iricigor/DiskVibe/releases/download/v0.1.71/DiskVibe-Setup-win-x64.exe",
        bool prerelease = false, bool includeInstaller = true) => JsonSerializer.Serialize(new
        {
            tag_name = tag, draft = false, prerelease,
            html_url = "https://github.com/iricigor/DiskVibe/releases/tag/" + tag,
            assets = includeInstaller ? new[] { new { name = "DiskVibe-Setup-win-x64.exe", browser_download_url = download, size = Installer.Length, digest } } : []
        });

    [Fact]
    public async Task CheckReadsStableVersionAndVerifiedInstallerWithAnonymousGitHubHeaders()
    {
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://api.github.com/repos/iricigor/DiskVibe/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Contains("DiskVibe/", request.Headers.UserAgent.ToString());
            Assert.Null(request.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new StringContent(ReleaseJson(digest: Digest)) };
        }));
        var release = await new ReleaseUpdates(client).CheckAsync(CancellationToken.None);
        Assert.Equal(new Version(0, 1, 71), release.Version);
        Assert.Equal(Digest[7..], release.Sha256);
        Assert.Equal(4, release.Size);
        Assert.NotNull(release.Installer);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sha256:invalid")]
    public void MissingOrInvalidDigestStillAllowsViewingTheRelease(string? digest)
    {
        using var json = JsonDocument.Parse(ReleaseJson(digest: digest));
        var release = ReleaseUpdates.Parse(json.RootElement);
        Assert.Null(release.Sha256);
        Assert.Equal("github.com", release.Page.Host);
        using var noInstaller = JsonDocument.Parse(ReleaseJson(includeInstaller: false));
        Assert.Null(ReleaseUpdates.Parse(noInstaller.RootElement).Installer);
    }

    [Theory]
    [InlineData("v0.1.71-preview", false, "https://github.com/iricigor/DiskVibe/releases/download/v0.1.71/DiskVibe-Setup-win-x64.exe")]
    [InlineData("v0.1.71", true, "https://github.com/iricigor/DiskVibe/releases/download/v0.1.71/DiskVibe-Setup-win-x64.exe")]
    [InlineData("v0.1.71", false, "https://example.com/DiskVibe-Setup-win-x64.exe")]
    [InlineData("v0.1.71", false, "http://github.com/iricigor/DiskVibe/releases/download/v0.1.71/DiskVibe-Setup-win-x64.exe")]
    public void RejectsUnstableReleaseAndUntrustedDownload(string tag, bool prerelease, string download)
    {
        using var json = JsonDocument.Parse(ReleaseJson(tag, Digest, download, prerelease));
        Assert.Throws<InvalidDataException>(() => ReleaseUpdates.Parse(json.RootElement));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task GitHubErrorsAreNotReportedAsUpToDate(int status)
    {
        using var client = new HttpClient(new Handler(_ => new((HttpStatusCode)status)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new ReleaseUpdates(client).CheckAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    [InlineData(4, false)]
    public async Task DownloadAcceptsOnlyMatchingSizeAndDigestAndRemovesRejectedFiles(int size, bool matchingHash)
    {
        string path = Path.Combine(Path.GetTempPath(), "DiskVibe-update-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) }));
            using var json = JsonDocument.Parse(ReleaseJson(digest: Digest));
            var release = ReleaseUpdates.Parse(json.RootElement) with { Size = size, Sha256 = matchingHash ? Digest[7..] : new string('0', 64) };
            var download = new ReleaseUpdates(client).DownloadAsync(release, path, new Progress<int>(), CancellationToken.None);
            if (size == 4 && matchingHash)
            {
                await download;
                Assert.Equal(Installer, await File.ReadAllBytesAsync(path));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => download);
                Assert.False(File.Exists(path));
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task DownloadDoesNotOverwriteOrDeleteAnExistingFile()
    {
        string path = Path.Combine(Path.GetTempPath(), "DiskVibe-update-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await File.WriteAllBytesAsync(path, Installer);
            using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) }));
            using var json = JsonDocument.Parse(ReleaseJson(digest: Digest));
            await Assert.ThrowsAsync<IOException>(() => new ReleaseUpdates(client).DownloadAsync(
                ReleaseUpdates.Parse(json.RootElement), path, new Progress<int>(), CancellationToken.None));
            Assert.Equal(Installer, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
